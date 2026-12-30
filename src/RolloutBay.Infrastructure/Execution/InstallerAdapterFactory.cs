using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Resolves the appropriate <see cref="IInstallerAdapter"/> for a given <see cref="InstallerType"/>.
/// </summary>
public sealed class InstallerAdapterFactory
{
    private readonly IReadOnlyList<IInstallerAdapter> _adapters;

    public InstallerAdapterFactory(IEnumerable<IInstallerAdapter> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        _adapters = adapters.ToList();
    }

    public static InstallerAdapterFactory CreateDefault(
        IProcessRunner? processRunner = null,
        string? msiLogsDirectory = null,
        string? wingetExecutable = "winget.exe")
    {
        var runner = processRunner ?? new ProcessJobRunner();
        return new InstallerAdapterFactory(
        [
            new MsiInstallerAdapter(runner, msiLogsDirectory),
            new ExeInstallerAdapter(runner),
            new MsixInstallerAdapter(runner),
            new OdtInstallerAdapter(runner),
            new PowerShellInstallerAdapter(runner),
            new WinGetInstallerAdapter(
                runner,
                wingetExecutable,
                isSourceOfficial: ct => WinGetSourceTrust.IsOfficialAsync(runner, wingetExecutable!, ct))
        ]);
    }

    public IInstallerAdapter Resolve(InstallerType installerType)
    {
        var adapter = _adapters.FirstOrDefault(a => a.CanHandle(installerType));
        return adapter ?? throw new NotSupportedException($"No installer adapter registered for '{installerType}'.");
    }
}
