using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace RolloutBay.Infrastructure.Environment;

public sealed record SystemEnvironmentInfo(
    string MachineName,
    string UserIdentity,
    string OsDescription,
    Version OsVersion,
    string Architecture,
    bool IsElevated,
    string JoinType = "Workgroup");

public static class SystemEnvironmentDetector
{
    public static SystemEnvironmentInfo Detect()
    {
        var isElevated = false;
        var identityName = System.Environment.UserName;
        var joinType = "Workgroup";

        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            identityName = identity.Name;
            var principal = new WindowsPrincipal(identity);
            isElevated = principal.IsInRole(WindowsBuiltInRole.Administrator);
            joinType = DetectDomainJoinType(identityName, System.Environment.MachineName, System.Environment.UserDomainName);
        }

        return new SystemEnvironmentInfo(
            MachineName: System.Environment.MachineName,
            UserIdentity: identityName,
            OsDescription: RuntimeInformation.OSDescription,
            OsVersion: System.Environment.OSVersion.Version,
            Architecture: RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            IsElevated: isElevated,
            JoinType: joinType);
    }

    internal static string DetectDomainJoinType(string identityName, string machineName, string userDomainName)
    {
        var isEntraJoined = false;
        var isOnPremDomain = false;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var cloudJoinKey = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");
                if (cloudJoinKey is not null && cloudJoinKey.SubKeyCount > 0)
                {
                    isEntraJoined = true;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                // Ignore read-only probe errors.
            }

            if (!isEntraJoined && identityName.StartsWith("AzureAD\\", StringComparison.OrdinalIgnoreCase))
            {
                isEntraJoined = true;
            }

            if (!string.IsNullOrWhiteSpace(userDomainName)
                && !string.Equals(userDomainName, machineName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(userDomainName, "AzureAD", StringComparison.OrdinalIgnoreCase))
            {
                isOnPremDomain = true;
            }
        }

        return (isEntraJoined, isOnPremDomain) switch
        {
            (true, true) => "HybridEntraAd",
            (true, false) => "EntraIdJoined",
            (false, true) => "ActiveDirectory",
            _ => "Workgroup"
        };
    }
}
