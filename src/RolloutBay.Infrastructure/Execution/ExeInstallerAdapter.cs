using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Installs executable installers (Inno Setup, NSIS, WiX Burn, InstallShield, and Custom)
/// using direct process invocation and subtype-appropriate silent argument defaults.
/// </summary>
public sealed class ExeInstallerAdapter : IInstallerAdapter
{
    private readonly IProcessRunner _processRunner;

    public ExeInstallerAdapter(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public bool CanHandle(InstallerType installerType) => installerType is
        InstallerType.ExeInnoSetup or
        InstallerType.ExeNsis or
        InstallerType.ExeWixBurn or
        InstallerType.ExeInstallShield or
        InstallerType.ExeCustom;

    public async Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        string verifiedFilePath,
        InstallMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedFilePath);

        var startedAt = DateTimeOffset.UtcNow;
        var arguments = package.SilentArguments.Count > 0
            ? package.SilentArguments.ToList()
            : GetDefaultSilentArguments(package.InstallerType);

        AdapterOutcomeHelper.ValidateSafeArguments(arguments);

        var request = new ProcessExecutionRequest(
            FileName: verifiedFilePath,
            Arguments: arguments,
            WorkingDirectory: Path.GetDirectoryName(verifiedFilePath),
            TimeoutSeconds: AdapterOutcomeHelper.TimeLimit(package));

        var result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return AdapterOutcomeHelper.FromProcessResult(package, mode, result, startedAt);
    }

    private static List<string> GetDefaultSilentArguments(InstallerType installerType) => installerType switch
    {
        InstallerType.ExeInnoSetup => ["/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"],
        InstallerType.ExeNsis => ["/S"],
        InstallerType.ExeWixBurn => ["/install", "/quiet", "/norestart"],
        InstallerType.ExeInstallShield => ["/s", "/v\"/qn /norestart\""],
        _ => []
    };
}
