using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Optional online installer adapter invoking Windows Package Manager (winget)
/// with exact package ID matching and silent flags.
/// </summary>
public sealed class WinGetInstallerAdapter : IInstallerAdapter
{
    private const int NoApplicableInstallerExitCode = unchecked((int)0x8A150010);
    private const int DownloadFailedExitCode = unchecked((int)0x8A150008);
    private const int NoNetworkExitCode = unchecked((int)0x8A150107);

    private readonly IProcessRunner _processRunner;
    private readonly string? _wingetExecutable;
    private readonly IAppxInventory _appxInventory;
    private readonly Func<CancellationToken, Task<bool>>? _isSourceOfficial;

    /// <param name="isSourceOfficial">Asked before every install from the community source.</param>
    /// <param name="wingetExecutable">Null when no trustworthy winget.exe exists; installs then fail instead of guessing.</param>
    public WinGetInstallerAdapter(
        IProcessRunner processRunner,
        string? wingetExecutable = "winget.exe",
        IAppxInventory? appxInventory = null,
        Func<CancellationToken, Task<bool>>? isSourceOfficial = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _wingetExecutable = wingetExecutable;
        _appxInventory = appxInventory ?? new WindowsAppxInventory();
        _isSourceOfficial = isSourceOfficial;
    }

    public bool CanHandle(InstallerType installerType) => installerType == InstallerType.WinGet;

    public async Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        string verifiedFilePath,
        InstallMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);

        var startedAt = DateTimeOffset.UtcNow;
        var wingetId = package.Source.WingetId?.Trim();

        if (string.IsNullOrWhiteSpace(wingetId) || !IsValidWingetId(wingetId))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"Invalid or missing WinGet package ID for '{package.Id}'.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (mode == InstallMode.OfflineOnly)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SourceNotFound,
                Message: $"Offline installer not found for '{package.Id}'.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (_wingetExecutable is null)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SourceNotFound,
                Message: InstallOutcome.WinGetMissingMessage,
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        var isStoreId = IsMicrosoftStoreId(wingetId);
        if (!isStoreId && _isSourceOfficial is not null && !await _isSourceOfficial(cancellationToken).ConfigureAwait(false))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.IntegrityVerificationFailed,
                Message: WinGetSourceTrust.UntrustedMessage,
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        var arguments = new List<string>
        {
            "install",
            "--id",
            wingetId,
            "--exact",
            "--silent",
            "--accept-package-agreements",
            "--accept-source-agreements",
            "--disable-interactivity"
        };

        if (isStoreId)
        {
            arguments.Add("--source");
            arguments.Add("msstore");
        }
        else
        {
            // Pin the community source so an ID can never resolve to another configured repository.
            arguments.Add("--source");
            arguments.Add("winget");

            if (!package.Source.WingetScopeUndeclared)
            {
                arguments.Add("--scope");
                arguments.Add(package.Scope == InstallScope.PerMachine ? "machine" : "user");
            }
        }

        // Never add "--locale": WinGet treats it as a requirement and rejects every installer that does not
        // declare that language. Without it WinGet already prefers the display languages of Windows.
        AdapterOutcomeHelper.ValidateSafeArguments(arguments);

        var request = new ProcessExecutionRequest(
            FileName: _wingetExecutable,
            Arguments: arguments,
            TimeoutSeconds: AdapterOutcomeHelper.DownloadTimeLimit(package),
            Utf8Output: true);

        // Asked before WinGet runs: only an app that nobody had may be removed again.
        var family = arguments[^1] == "machine" ? package.Detection?.AppxPackageFamily : null;
        var isNewHere = !string.IsNullOrWhiteSpace(family) && !_appxInventory.MayBelongToAnyUser(family);

        try
        {
            return await InstallAsync(package, mode, request, isNewHere, startedAt, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (FindUnusableApp(package, request) is { Missing.Count: > 0 } unusable)
        {
            // WinGet had already put the app on the computer when it was stopped.
            await TryRemoveAsync(package, unusable.App, isNewHere).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        InstallMode mode,
        ProcessExecutionRequest request,
        bool isNewHere,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        var arguments = request.Arguments;
        var remainingSeconds = request.TimeoutSeconds;
        async Task<ProcessExecutionResult> RunWinGetAsync(IReadOnlyList<string> withArguments)
        {
            // All attempts share one limit; the last one still gets a minute.
            var run = await _processRunner.RunAsync(
                request with { Arguments = withArguments, TimeoutSeconds = Math.Max(remainingSeconds, 60) },
                cancellationToken).ConfigureAwait(false);
            remainingSeconds -= (int)run.Duration.TotalSeconds;
            return run;
        }

        var result = await RunWinGetAsync(arguments).ConfigureAwait(false);
        var isRetried = false;
        if (IsDependencyFailure(result)
            && arguments[^1] == "machine"
            && !string.IsNullOrWhiteSpace(package.Detection?.AppxPackageFamily))
        {
            // WinGet applies "--scope machine" to the dependencies too, but framework packages have no such installer.
            // Without a scope it installs them; after that the app itself can be installed for all users.
            // Only for MSIX: a classic installer could leave a second copy in the administrator's profile.
            result = await RunWinGetAsync([.. arguments.SkipLast(2)]).ConfigureAwait(false);
            isRetried = true;
            if (!result.TimedOut && (result.ExitCode == 0 || IsAlreadyInstalled(result.ExitCode)))
            {
                result = await RunWinGetAsync([.. arguments, "--skip-dependencies"]).ConfigureAwait(false);
            }
        }

        var outcome = AdapterOutcomeHelper.FromProcessResult(package, mode, result, startedAt);
        if ((result.TimedOut || result.ExitCode == 0) && FindUnusableApp(package, request) is { Missing.Count: > 0 } unusable)
        {
            // Left in place it would look installed from now on, and nobody could start it.
            var removal = await TryRemoveAsync(package, unusable.App, isNewHere).ConfigureAwait(false);
            return outcome with
            {
                Status = InstallStatus.Failed,
                ErrorCategory = ErrorCategory.DependencyFailed,
                VerificationPassed = false,
                Message = $"The app cannot start without {string.Join(", ", unusable.Missing)}, which WinGet did not install. {removal}"
            };
        }

        if (result.TimedOut)
        {
            return outcome with { Message = $"WinGet did not finish within {request.TimeoutSeconds}s and was stopped." };
        }

        if (result.ExitCode == NoApplicableInstallerExitCode)
        {
            return outcome with { Message = "WinGet has no installer for the selected install scope or this computer." };
        }

        if (IsDependencyFailure(result))
        {
            return outcome with
            {
                ErrorCategory = ErrorCategory.DependencyFailed,
                Message = $"WinGet could not install a component that this app needs (0x{result.ExitCode:X8})."
            };
        }

        switch (unchecked((uint)result.ExitCode))
        {
            case var _ when isRetried && IsAlreadyInstalled(result.ExitCode):
                // The copy from the retry above may be the one that WinGet found. The check after the installation decides.
                return outcome with
                {
                    Status = InstallStatus.Succeeded,
                    ErrorCategory = ErrorCategory.None,
                    Message = $"WinGet reports that this version is already installed (0x{result.ExitCode:X8})."
                };
            case var _ when IsAlreadyInstalled(result.ExitCode):
                return outcome with
                {
                    Status = InstallStatus.SkippedAlreadyInstalled,
                    ErrorCategory = ErrorCategory.AlreadyInstalled,
                    VerificationPassed = true,
                    Message = $"WinGet reports that this or a newer version is already installed (0x{result.ExitCode:X8})."
                };
            case 0x8A150109 or 0x8A15010B:
                return outcome with
                {
                    Status = InstallStatus.SucceededRebootRequired,
                    ErrorCategory = ErrorCategory.None,
                    VerificationPassed = true,
                    Message = $"Installation succeeded; system restart required (0x{result.ExitCode:X8})."
                };
        }

        return IsNetworkFailure(result.ExitCode)
            ? outcome with
            {
                ErrorCategory = ErrorCategory.NetworkInterrupted,
                Message = $"WinGet could not reach the server or download the installer (0x{result.ExitCode:X8}). Check the internet connection."
            }
            : outcome;
    }

    /// <summary>
    /// WinGet returns 0 and Windows lists an MSIX app even when a component is missing that the WinGet manifest does not name.
    /// </summary>
    private UnusableApp? FindUnusableApp(PackageDefinition package, ProcessExecutionRequest request)
    {
        if (request.Arguments[^1] != "machine"
            || package.Detection?.AppxPackageFamily is not { Length: > 0 } family
            || AppxPackageFinder.Find(family, null, _appxInventory) is not { IsPerUser: false } app)
        {
            return null;
        }

        var missing = _appxInventory.GetCurrentUserPackages(family).SelectMany(_appxInventory.GetMissingComponents).Distinct().ToList();
        return new UnusableApp(app, missing);
    }

    /// <summary>Tells in one sentence what happened to the app. A stop request of the user does not interrupt this.</summary>
    private async Task<string> TryRemoveAsync(PackageDefinition package, InstalledApplicationRecord app, bool isNewHere)
    {
        if (!isNewHere)
        {
            return "The app was already on this computer before, so it was not removed.";
        }

        const string notRemoved = "The app could not be removed; remove it in Windows Settings.";
        if (!SoftwareUninstallService.MayRemoveForAllUsers(package, app.AppxPackageFullName!)
            || UninstallCommandBuilder.Build(app) is not { } removal)
        {
            return notRemoved;
        }

        try
        {
            var result = await _processRunner.RunAsync(
                new ProcessExecutionRequest(removal.FileName, removal.Arguments, TimeoutSeconds: 120),
                CancellationToken.None).ConfigureAwait(false);
            return result is { TimedOut: false, ExitCode: 0 }
                && AppxPackageFinder.Find(package.Detection!.AppxPackageFamily!, null, _appxInventory) is null
                    ? "The app was removed again."
                    : notRemoved;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return notRemoved;
        }
    }

    private sealed record UnusableApp(InstalledApplicationRecord App, IReadOnlyList<string> Missing);

    private static bool IsAlreadyInstalled(int exitCode) =>
        unchecked((uint)exitCode) is 0x8A15002B or 0x8A150061 or 0x8A15010D or 0x8A15010E;

    private static bool IsDependencyFailure(ProcessExecutionResult result) =>
        !result.TimedOut && unchecked((uint)result.ExitCode) is 0x8A150104 or 0x8A150110;

    /// <summary>WinINet and WinHTTP errors (12000-12175) are returned by WinGet as 0x80072EE0-0x80072F8F.</summary>
    internal static bool IsNetworkFailure(int exitCode) =>
        exitCode is DownloadFailedExitCode or NoNetworkExitCode || unchecked((uint)exitCode) is >= 0x80072EE0 and <= 0x80072F8F;

    public static bool IsMicrosoftStoreId(string id) =>
        !string.IsNullOrWhiteSpace(id)
        && !id.Contains('.', StringComparison.Ordinal)
        && id.Length is >= 10 and <= 16
        && id.All(char.IsLetterOrDigit)
        && (id.StartsWith('9') || id.StartsWith("XP", StringComparison.OrdinalIgnoreCase));

    private static bool IsValidWingetId(string id) =>
        id.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+');
}
