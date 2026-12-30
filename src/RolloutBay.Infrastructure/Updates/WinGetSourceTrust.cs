using System.ComponentModel;
using System.Text.Json;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>
/// "--source winget" names a source, but an administrator can replace what is behind that name. Its list decides which address and
/// which hash an installer has, so it must be the signed list that Microsoft delivers over HTTPS.
/// </summary>
public static class WinGetSourceTrust
{
    public const string UntrustedMessage = "The WinGet source \"winget\" could not be confirmed as the official one from Microsoft.";

    private const string OfficialHost = "cdn.winget.microsoft.com";
    private const string OfficialPackage = "Microsoft.Winget.Source_8wekyb3d8bbwe";
    private const string OfficialType = "Microsoft.PreIndexed.Package";

    public static async Task<bool> IsOfficialAsync(IProcessRunner processRunner, string wingetExecutable, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        try
        {
            var run = await processRunner.RunAsync(
                new ProcessExecutionRequest(
                    wingetExecutable,
                    ["source", "export", "--name", "winget", "--disable-interactivity"],
                    TimeoutSeconds: 180,
                    EnvironmentVariables: WinGetLocator.GetSystemAccountEnvironment(wingetExecutable),
                    Utf8Output: true),
                cancellationToken).ConfigureAwait(false);
            return !run.TimedOut && run.ExitCode == 0 && IsOfficial(run.StandardOutput);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    public static bool IsOfficial(string exportedSource)
    {
        ArgumentNullException.ThrowIfNull(exportedSource);
        try
        {
            using var json = JsonDocument.Parse(exportedSource.TrimStart('\uFEFF'));
            string? Read(string name) => json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
            return Read("Name") == "winget"
                && Read("Type") == OfficialType
                && Read("Identifier") == OfficialPackage
                && Read("Data") == OfficialPackage
                && Uri.TryCreate(Read("Arg"), UriKind.Absolute, out var address)
                && address is { Scheme: "https", Host: OfficialHost, IsDefaultPort: true, UserInfo: "" };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
