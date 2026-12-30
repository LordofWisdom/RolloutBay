using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using RolloutBay.Infrastructure.Detection;

namespace RolloutBay.Infrastructure.Execution;

public sealed record UninstallCommandPlan(
    string FileName,
    IReadOnlyList<string> Arguments,
    bool RequiresElevation,
    string StrategyDescription,
    int? OwnSuccessCode = null,
    int? RemovedWithLeftoversCode = null);

/// <summary>
/// Builds shell-free, command-injection-resistant silent uninstallation plans from
/// verified Windows Registry Uninstall metadata (MSI ProductCode, Appx FullName, or EXE uninstaller).
/// </summary>
public static class UninstallCommandBuilder
{
    private static readonly Regex MsiGuidPattern = new(
        @"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SafeAppxNamePattern = new(
        @"\A[A-Za-z0-9._~+-]{3,200}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string ChromiumSilentFlag = "--force-uninstall";
    private const int ChromiumUninstalled = 19;
    private const int ChromiumUninstallFailed = 20;

    private static readonly HashSet<string> BlockedShellHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe",
        "powershell.exe",
        "pwsh.exe",
        "wscript.exe",
        "cscript.exe",
        "mshta.exe",
        "rundll32.exe",
        "regsvr32.exe",
        "certutil.exe",
        "bitsadmin.exe",
        "forfiles.exe",
        "pcalua.exe",
        "hh.exe",
        "installutil.exe",
        "msbuild.exe",
        "conhost.exe",
        "wt.exe",
        "explorer.exe",
        "control.exe",
        "cmstp.exe",
        "odbcconf.exe",
        "bash.exe",
        "wsl.exe",
        "ssh.exe"
    };

    private static readonly SearchValues<char> ForbiddenShellChars = SearchValues.Create("&|;`<>\r\n\0^");

    public static UninstallCommandPlan? Build(InstalledApplicationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        // 1. MSI ProductCode (most reliable & cleanest Windows Uninstall)
        var msiGuid = ExtractMsiProductCode(record);
        if (!string.IsNullOrWhiteSpace(msiGuid))
        {
            var msiexecPath = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
                "msiexec.exe");

            return new UninstallCommandPlan(
                FileName: msiexecPath,
                Arguments: ["/x", msiGuid, "/qn", "/norestart"],
                RequiresElevation: !record.IsPerUser,
                StrategyDescription: $"MSI Quiet Uninstall ({msiGuid})");
        }

        // 2. MSIX / Appx Package
        if (!string.IsNullOrWhiteSpace(record.AppxPackageFullName))
        {
            var fullName = record.AppxPackageFullName.Trim();
            if (!SafeAppxNamePattern.IsMatch(fullName))
            {
                return null;
            }

            // Without -AllUsers Windows removes the app only from the administrator's own profile
            // and installs it again for every new user.
            var allUsers = record.IsPerUser ? string.Empty : " -AllUsers";
            var psExe = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");

            return new UninstallCommandPlan(
                FileName: psExe,
                Arguments:
                [
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-Command",
                    $"Remove-AppxPackage -Package '{fullName}'{allUsers} -ErrorAction Stop"
                ],
                RequiresElevation: !record.IsPerUser,
                StrategyDescription: $"MSIX/Appx Uninstall ({fullName})");
        }

        // 3. EXE Uninstaller (QuietUninstallString preferred, else UninstallString with safe quiet flags)
        var rawCommand = !string.IsNullOrWhiteSpace(record.QuietUninstallString)
            ? record.QuietUninstallString!
            : record.UninstallString;

        if (string.IsNullOrWhiteSpace(rawCommand))
        {
            return null;
        }

        var isQuietString = !string.IsNullOrWhiteSpace(record.QuietUninstallString);
        return BuildExeUninstallPlan(rawCommand, isQuietString, !record.IsPerUser);
    }

    internal static UninstallCommandPlan? BuildExeUninstallPlan(string rawCommand, bool isAlreadyQuiet, bool requiresElevation)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
        {
            return null;
        }

        // The environment belongs to the user, who could redirect %windir% to a folder of their own.
        rawCommand = ElevatedProcessEnvironment.ExpandKnownFolders(rawCommand);
        if (WithoutBundlePathAmpersand(rawCommand).AsSpan().IndexOfAny(ForbiddenShellChars) >= 0
            || rawCommand.Contains("$(", StringComparison.Ordinal))
        {
            return null;
        }

        if (!TrySplitExecutableAndArguments(rawCommand.Trim(), out var exePath, out var args))
        {
            return null;
        }

        var expandedExe = exePath.Trim('"');
        if (string.IsNullOrWhiteSpace(expandedExe)
            || expandedExe.StartsWith(@"\\", StringComparison.Ordinal)
            || !Path.IsPathRooted(expandedExe))
        {
            return null;
        }

        var exeName = Path.GetFileName(expandedExe);
        if (string.IsNullOrWhiteSpace(exeName)
            || !string.Equals(Path.GetExtension(exeName), ".exe", StringComparison.OrdinalIgnoreCase)
            || BlockedShellHosts.Contains(exeName))
        {
            return null;
        }

        if (exeName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            var match = MsiGuidPattern.Match(rawCommand);
            if (!match.Success)
            {
                return null;
            }

            var sysMsiExec = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
                "msiexec.exe");

            return new UninstallCommandPlan(
                FileName: sysMsiExec,
                Arguments: ["/x", match.Value, "/qn", "/norestart"],
                RequiresElevation: requiresElevation,
                StrategyDescription: $"MSI Quiet Uninstall ({match.Value})");
        }

        if (args.Any(a => a.StartsWith("--msedge", StringComparison.OrdinalIgnoreCase)))
        {
            // Windows and other apps need Edge and its WebView2; Windows itself does not offer to remove them either.
            return null;
        }

        var finalArgs = new List<string>(args);
        if (IsInnoSetupUninstaller(exeName))
        {
            // Inno Setup registers "/SILENT" itself. That alone may still ask questions and restart the computer.
            finalArgs.RemoveAll(a => a.Equals("/SILENT", StringComparison.OrdinalIgnoreCase));
            foreach (var flag in (string[])["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"])
            {
                if (!finalArgs.Contains(flag, StringComparer.OrdinalIgnoreCase))
                {
                    finalArgs.Add(flag);
                }
            }
        }
        else if (IsChromiumUninstaller(expandedExe, finalArgs))
        {
            // Chromium browsers ignore "/S" and wait for an answer; this switch leaves the question out.
            if (!finalArgs.Contains(ChromiumSilentFlag, StringComparer.OrdinalIgnoreCase))
            {
                finalArgs.Add(ChromiumSilentFlag);
            }
        }
        else if (exeName.Equals("opera.exe", StringComparison.OrdinalIgnoreCase))
        {
            // With "/S" or "/silent" Opera reports success and removes nothing.
            finalArgs = ["--uninstall", "--runimmediately", "--deleteuserprofile=0"];
        }
        else if (exeName.Equals("tcunin64.exe", StringComparison.OrdinalIgnoreCase) || exeName.Equals("tcuninst.exe", StringComparison.OrdinalIgnoreCase))
        {
            // Total Commander
            finalArgs = ["/7"];
        }
        else if (exeName.Equals("Creative Cloud Uninstaller.exe", StringComparison.OrdinalIgnoreCase))
        {
            // With "/S" it reports success and removes nothing.
            finalArgs = ["-u"];
        }
        else if (exeName.Equals("OfficeClickToRun.exe", StringComparison.OrdinalIgnoreCase))
        {
            // Office does not know "/S" and would wait for an answer in a window that nobody sees.
            finalArgs.RemoveAll(a => a.StartsWith("DisplayLevel=", StringComparison.OrdinalIgnoreCase));
            finalArgs.Add("DisplayLevel=False");
        }
        else if (expandedExe.Contains("Package Cache", StringComparison.OrdinalIgnoreCase))
        {
            // Setup bundles restart the computer after a quiet removal unless told otherwise.
            foreach (var flag in (string[])["/uninstall", "/quiet", "/norestart"])
            {
                if (!finalArgs.Contains(flag, StringComparer.OrdinalIgnoreCase)) finalArgs.Add(flag);
            }
        }
        else if (!isAlreadyQuiet && !HasQuietArgument(finalArgs))
        {
            finalArgs.Add("/S");
        }

        AdapterOutcomeHelper.ValidateSafeArguments(finalArgs);

        var isChromium = IsChromiumUninstaller(expandedExe, finalArgs);
        return new UninstallCommandPlan(
            FileName: expandedExe,
            Arguments: finalArgs,
            RequiresElevation: requiresElevation,
            StrategyDescription: isAlreadyQuiet ? $"EXE Quiet Uninstall ({exeName})" : $"EXE Silent Uninstall ({exeName})",
            OwnSuccessCode: isChromium ? ChromiumUninstalled : null,
            // Also returned when only an empty folder could not be deleted; the caller checks whether the app is gone.
            RemovedWithLeftoversCode: isChromium ? ChromiumUninstallFailed : null);
    }

    /// <summary>
    /// "&amp;" is legal in a path ("Brother iPrint&amp;Scan Setup.exe") and no shell reads the command. Only the quoted path of a
    /// setup bundle in the machine-wide cache may hold the character; everything else is still checked in full.
    /// </summary>
    private static string WithoutBundlePathAmpersand(string rawCommand)
    {
        var command = rawCommand.Trim();
        var end = command.StartsWith('"') ? command.IndexOf('"', 1) : -1;
        if (end < 0)
        {
            return rawCommand;
        }

        var path = command[1..end];
        var cache = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData), "Package Cache") + Path.DirectorySeparatorChar;
        return path.StartsWith(cache, StringComparison.OrdinalIgnoreCase) && !path.Contains("..", StringComparison.Ordinal)
            ? path.Replace("&", string.Empty, StringComparison.Ordinal) + command[end..]
            : rawCommand;
    }

    internal static bool TrySplitExecutableAndArguments(string commandLine, out string executablePath, out List<string> arguments)
    {
        executablePath = string.Empty;
        arguments = [];

        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        // Case A: Quoted executable path ("C:\Program Files\App\unins000.exe" /SILENT)
        if (commandLine.StartsWith('"'))
        {
            var endQuote = commandLine.IndexOf('"', 1);
            if (endQuote <= 1)
            {
                return false;
            }

            executablePath = commandLine[1..endQuote].Trim();
            var remainder = commandLine[(endQuote + 1)..].Trim();
            arguments = TokenizeArguments(remainder);
            return !string.IsNullOrWhiteSpace(executablePath);
        }

        // Case B: Unquoted executable path ending in .exe (may contain spaces like C:\Program Files\App\uninstall.exe /S)
        var exeMarkerIndex = commandLine.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeMarkerIndex > 0)
        {
            var splitPos = exeMarkerIndex + 4;
            executablePath = commandLine[..splitPos].Trim();
            var remainder = splitPos < commandLine.Length ? commandLine[splitPos..].Trim() : string.Empty;
            arguments = TokenizeArguments(remainder);
            return !string.IsNullOrWhiteSpace(executablePath);
        }

        // Case C: Single whitespace-separated token
        var firstSpace = commandLine.IndexOf(' ');
        if (firstSpace < 0)
        {
            executablePath = commandLine;
            return true;
        }

        executablePath = commandLine[..firstSpace].Trim();
        arguments = TokenizeArguments(commandLine[(firstSpace + 1)..].Trim());
        return !string.IsNullOrWhiteSpace(executablePath);
    }

    private static string? ExtractMsiProductCode(InstalledApplicationRecord record)
    {
        var combined = $"{record.QuietUninstallString} {record.UninstallString}";
        // A setup bundle (WiX Burn) also has a GUID as its key, but Windows Installer does not know it.
        var isBundle = !record.IsWindowsInstaller
            && !string.IsNullOrWhiteSpace(combined)
            && !combined.Contains("msiexec", StringComparison.OrdinalIgnoreCase);
        if (!isBundle && !string.IsNullOrWhiteSpace(record.ProductCode) && MsiGuidPattern.IsMatch(record.ProductCode))
        {
            return MsiGuidPattern.Match(record.ProductCode).Value;
        }

        if (record.IsWindowsInstaller || combined.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
        {
            var match = MsiGuidPattern.Match(combined);
            if (match.Success)
            {
                return match.Value;
            }
        }

        return null;
    }

    private static bool HasQuietArgument(List<string> args) =>
        args.Any(a =>
            a.Equals("/S", StringComparison.Ordinal)
            || a.Equals("/s", StringComparison.Ordinal)
            || a.Equals("/quiet", StringComparison.OrdinalIgnoreCase)
            || a.Equals("/qn", StringComparison.OrdinalIgnoreCase)
            || a.Equals("/silent", StringComparison.OrdinalIgnoreCase)
            || a.Equals("/verysilent", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--silent", StringComparison.OrdinalIgnoreCase)
            || a.Equals("-ms", StringComparison.OrdinalIgnoreCase));

    private static bool IsChromiumUninstaller(string path, List<string> args) =>
        path.EndsWith(@"\Installer\setup.exe", StringComparison.OrdinalIgnoreCase)
        && args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase);

    private static bool IsInnoSetupUninstaller(string exeName) =>
        Regex.IsMatch(exeName, @"^unins\d+\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static List<string> TokenizeArguments(string input)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(input))
        {
            return tokens;
        }

        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in input)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
