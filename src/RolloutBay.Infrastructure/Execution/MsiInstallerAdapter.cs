using System.Text.RegularExpressions;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Installs Windows Installer (.msi) packages via msiexec.exe with silent flags,
/// optional verbose log output, and bounded retry on exit code 1618 (MSI busy).
/// </summary>
public sealed partial class MsiInstallerAdapter : IInstallerAdapter
{
    private readonly IProcessRunner _processRunner;
    private readonly string? _msiLogsDirectory;
    private readonly int _maxBusyRetries;
    private readonly TimeSpan _busyRetryDelay;

    public MsiInstallerAdapter(
        IProcessRunner processRunner,
        string? msiLogsDirectory = null,
        int maxBusyRetries = 3,
        TimeSpan? busyRetryDelay = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _msiLogsDirectory = msiLogsDirectory;
        _maxBusyRetries = Math.Clamp(maxBusyRetries, 0, 5);
        _busyRetryDelay = busyRetryDelay ?? TimeSpan.FromSeconds(10);
    }

    public bool CanHandle(InstallerType installerType) => installerType == InstallerType.Msi;

    public async Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        string verifiedFilePath,
        InstallMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedFilePath);

        var startedAt = DateTimeOffset.UtcNow;

        if (!string.Equals(Path.GetExtension(verifiedFilePath), ".msi", StringComparison.OrdinalIgnoreCase))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: "MsiInstallerAdapter only accepts .msi package files.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        var args = BuildArguments(package, verifiedFilePath);
        // The Worker is always elevated, whatever the package says about itself.
        ValidateSafeMsiArguments(package.SilentArguments, package.RequiresElevation || System.Environment.IsPrivilegedProcess);
        AdapterOutcomeHelper.ValidateSafeArguments(args);

        var msiexecPath = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
            "msiexec.exe");

        var request = new ProcessExecutionRequest(
            FileName: msiexecPath,
            Arguments: args,
            WorkingDirectory: Path.GetDirectoryName(verifiedFilePath),
            TimeoutSeconds: AdapterOutcomeHelper.TimeLimit(package),
            RawArguments: string.Join(' ', args.Select(Quote)));

        for (var attempt = 0; attempt <= _maxBusyRetries; attempt++)
        {
            var result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.TimedOut)
            {
                return AdapterOutcomeHelper.FromProcessResult(package, mode, result, startedAt);
            }

            var evaluation = ExitCodeClassifier.Classify(package, result.ExitCode);
            if (evaluation.Outcome == ExitCodeOutcome.RetryableBusy && attempt < _maxBusyRetries)
            {
                await Task.Delay(_busyRetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return AdapterOutcomeHelper.FromProcessResult(package, mode, result, startedAt);
        }

        return new InstallOutcome(
            PackageId: package.Id,
            PackageName: package.DisplayName,
            Version: package.Version,
            Status: InstallStatus.Failed,
            Mode: mode,
            ExitCode: 1618,
            ErrorCategory: ErrorCategory.InstallerError,
            Message: "Windows Installer remained busy (1618) after maximum retries.",
            VerificationPassed: false,
            StartedAtUtc: startedAt,
            FinishedAtUtc: DateTimeOffset.UtcNow);
    }

    internal List<string> BuildArguments(PackageDefinition package, string verifiedFilePath)
    {
        var args = new List<string> { "/i", verifiedFilePath };

        if (package.SilentArguments.Count > 0)
        {
            args.AddRange(package.SilentArguments);
        }
        else
        {
            args.Add("/qn");
            args.Add("/norestart");
        }

        if (!string.IsNullOrWhiteSpace(_msiLogsDirectory))
        {
            Directory.CreateDirectory(_msiLogsDirectory);
            var safeId = string.Concat(package.Id.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            var logFile = Path.Combine(_msiLogsDirectory, $"msi-{safeId}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.log");
            args.Add("/l*v");
            args.Add(logFile);
        }

        return args;
    }

    /// <summary>
    /// msiexec needs NAME="value"; for "NAME=value" it opens a hidden help window and never exits.
    /// Arguments that contain a quote never get here.
    /// </summary>
    private static string Quote(string argument)
    {
        if (!argument.Any(char.IsWhiteSpace))
        {
            return argument;
        }

        var equals = argument.IndexOf('=', StringComparison.Ordinal);
        return PublicProperty().IsMatch(argument)
            ? $"{argument[..equals]}=\"{argument[(equals + 1)..]}\""
            : $"\"{argument}\"";
    }

    /// <summary>
    /// Only the .msi itself is verified, so nothing in the catalog may add a transform, a patch or a second action.
    /// Quotes are refused because msiexec does not honour the \" escape that .NET writes, which would let a value end early.
    /// Log switches are refused because msiexec would write the log over any file, with administrator rights.
    /// </summary>
    internal static void ValidateSafeMsiArguments(IEnumerable<string> silentArguments, bool elevated)
    {
        foreach (var arg in silentArguments)
        {
            var trimmed = arg.Trim();
            var isAllowed = SilentSwitch().IsMatch(trimmed)
                || (PublicProperty().IsMatch(trimmed)
                    && !ForbiddenProperty().IsMatch(trimmed)
                    && !(elevated && IsFolderOutsideProgramFiles(trimmed)));
            if (!isAllowed)
            {
                throw new InvalidOperationException($"Forbidden MSI install argument: '{trimmed}'.");
            }
        }
    }

    /// <summary>Programs in a folder that every user can change could be replaced after an installation for all users.</summary>
    private static bool IsFolderOutsideProgramFiles(string property)
    {
        var equals = property.IndexOf('=', StringComparison.Ordinal);
        var folder = property[(equals + 1)..].Trim();
        if (!FolderPropertyName().IsMatch(property[..equals]) || folder.IndexOfAny(['\\', '/', ':']) < 0)
        {
            return false;
        }

        return !Path.IsPathFullyQualified(folder)
            || !new[] { System.Environment.SpecialFolder.ProgramFiles, System.Environment.SpecialFolder.ProgramFilesX86 }
                .Any(root => PathGuard.IsPathUnderRoot(System.Environment.GetFolderPath(root), folder));
    }

    [GeneratedRegex(@"^[/-](q[nbrf]?[-+!]*|quiet|passive|norestart|promptrestart|forcerestart)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SilentSwitch();

    [GeneratedRegex(@"^[A-Z_][A-Z0-9_.]*=[^""]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublicProperty();

    [GeneratedRegex("(DIR|DIRECTORY|FOLDER|LOCATION|PATH|ROOT)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FolderPropertyName();

    [GeneratedRegex(@"(^|[\s""])(TRANSFORMS|PATCH|MSIPATCHREMOVE|ACTION|REMOVE|ADVERTISE|REINSTALL|REINSTALLMODE)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenProperty();
}
