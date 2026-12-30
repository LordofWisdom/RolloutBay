using System.Xml;
using System.Xml.Linq;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Installs Microsoft Office via Office Deployment Tool (setup.exe /configure &lt;xml&gt;)
/// after validating the companion XML configuration file with DTD processing disabled.
/// </summary>
public sealed class OdtInstallerAdapter : IInstallerAdapter
{
    private readonly IProcessRunner _processRunner;

    public OdtInstallerAdapter(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public bool CanHandle(InstallerType installerType) => installerType == InstallerType.Odt;

    public async Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        string verifiedFilePath,
        InstallMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedFilePath);

        var startedAt = DateTimeOffset.UtcNow;
        var setupDir = Path.GetDirectoryName(verifiedFilePath);
        if (string.IsNullOrWhiteSpace(setupDir))
        {
            return BuildFailure(package, mode, ErrorCategory.SourceNotFound, "Invalid ODT setup directory.", startedAt);
        }

        var configRelative = ResolveConfigurationArg(package.SilentArguments);
        string configFullPath;
        try
        {
            configFullPath = PathGuard.ResolveSafePath(setupDir, configRelative);
        }
        catch (PathSecurityException ex)
        {
            return BuildFailure(package, mode, ErrorCategory.SecurityPolicyViolation, ex.Message, startedAt);
        }

        if (!File.Exists(configFullPath))
        {
            return BuildFailure(
                package,
                mode,
                ErrorCategory.SourceNotFound,
                $"ODT configuration XML not found: '{configFullPath}'.",
                startedAt);
        }

        if (!TryValidateOdtXml(configFullPath, out var xmlError))
        {
            return BuildFailure(
                package,
                mode,
                ErrorCategory.SecurityPolicyViolation,
                $"ODT XML validation failed: {xmlError}",
                startedAt);
        }

        var arguments = new List<string> { "/configure", configFullPath };
        AdapterOutcomeHelper.ValidateSafeArguments(arguments);

        var request = new ProcessExecutionRequest(
            FileName: verifiedFilePath,
            Arguments: arguments,
            WorkingDirectory: setupDir,
            TimeoutSeconds: AdapterOutcomeHelper.TimeLimit(package));

        var result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return AdapterOutcomeHelper.FromProcessResult(package, mode, result, startedAt);
    }

    private static string ResolveConfigurationArg(IReadOnlyList<string> silentArguments)
    {
        for (var i = 0; i < silentArguments.Count - 1; i++)
        {
            if (string.Equals(silentArguments[i], "/configure", StringComparison.OrdinalIgnoreCase))
            {
                return silentArguments[i + 1];
            }
        }

        return "Configuration.xml";
    }

    private static bool TryValidateOdtXml(string xmlPath, out string error)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            using var reader = XmlReader.Create(xmlPath, settings);
            var doc = XDocument.Load(reader);
            if (doc.Root is null || !string.Equals(doc.Root.Name.LocalName, "Configuration", StringComparison.OrdinalIgnoreCase))
            {
                error = "Root element must be <Configuration>.";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static InstallOutcome BuildFailure(
        PackageDefinition package,
        InstallMode mode,
        ErrorCategory category,
        string message,
        DateTimeOffset startedAt) =>
        new(
            PackageId: package.Id,
            PackageName: package.DisplayName,
            Version: package.Version,
            Status: InstallStatus.Failed,
            Mode: mode,
            ExitCode: null,
            ErrorCategory: category,
            Message: message,
            VerificationPassed: false,
            StartedAtUtc: startedAt,
            FinishedAtUtc: DateTimeOffset.UtcNow);
}
