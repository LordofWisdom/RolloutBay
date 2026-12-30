using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>Runs the real copy step of the installer in Windows PowerShell, with every target inside a temporary folder.</summary>
public sealed class InstallScriptTests : IDisposable
{
    private const string InternetMark = "[ZoneTransfer]\r\nZoneId=3\r\n";
    private readonly string _temp = Directory.CreateTempSubdirectory("rb-install-").FullName;

    private string Source => Path.Combine(_temp, "download");
    private string ProgramFiles => Path.Combine(_temp, "Program Files");
    private string Target => Path.Combine(ProgramFiles, "RolloutBay");

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Fact]
    public async Task InstalledFiles_HaveOnlyTheCheckedContent()
    {
        // Windows warns about every start of a program that has the internet mark, also about the administrator step.
        string[] names = ["RolloutBay.Desktop.exe", "RolloutBay.Worker.exe", @"catalog\packages.sample.json"];
        PrepareDownload(names);
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(Source, name) + ":Zone.Identifier", InternetMark);
            File.WriteAllText(Path.Combine(Source, name) + ":other", "not covered by the checksum");
        }

        var (exitCode, text) = await InstallAsync();

        Assert.True(exitCode == 0, text);
        foreach (var name in names)
        {
            var installed = Path.Combine(Target, name);
            Assert.Equal("content of " + name, File.ReadAllText(installed));
            Assert.False(File.Exists(installed + ":Zone.Identifier"), name);
            Assert.False(File.Exists(installed + ":other"), name);
        }

        Assert.True(File.Exists(Path.Combine(Source, names[0]) + ":Zone.Identifier"), "The download itself must stay as it is.");
        Assert.Equal([Target], Directory.GetDirectories(ProgramFiles));
    }

    [Fact]
    public async Task ChangedFile_IsNotInstalled()
    {
        PrepareDownload("RolloutBay.Desktop.exe", "RolloutBay.Worker.exe");
        File.WriteAllText(Path.Combine(Source, "RolloutBay.Worker.exe"), "changed");

        var (exitCode, text) = await InstallAsync();

        Assert.NotEqual(0, exitCode);
        Assert.Contains("RolloutBay.Worker.exe", text, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(ProgramFiles));
    }

    private void PrepareDownload(params string[] names)
    {
        Directory.CreateDirectory(ProgramFiles);
        var sums = new StringBuilder();
        foreach (var name in names)
        {
            var file = Path.Combine(Source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "content of " + name);
            sums.Append(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))).Append("  ").AppendLine(name);
        }

        File.WriteAllText(Path.Combine(Source, "SHA256SUMS.txt"), sums.ToString());
    }

    private async Task<(int ExitCode, string Text)> InstallAsync()
    {
        // Everything before this line only defines names. The part after it would ask for administrator rights.
        var script = File.ReadAllText(Path.Combine(DesktopXamlTests.RepositoryRoot(), "scripts", "install", "Install-RolloutBay.ps1"));
        var end = script.IndexOf("$isAdmin =", StringComparison.Ordinal);
        Assert.True(end > 0);

        var test = $$"""
            {{script[..end]}}
            $programFiles = '{{ProgramFiles}}'
            $target = '{{Target}}'
            $workerFolder = '{{ProgramFiles}} Worker'
            $shortcut = '{{Path.Combine(_temp, "RolloutBay.lnk")}}'
            $registryKey = '{{Path.Combine(_temp, "registry")}}'
            function Set-ItemProperty { }
            try { Install-Copy } catch { $_.Exception.Message; exit 1 }
            """;
        var file = Path.Combine(Source, "test.ps1");
        File.WriteAllText(file, test, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var start = new ProcessStartInfo(Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await error);
    }
}
