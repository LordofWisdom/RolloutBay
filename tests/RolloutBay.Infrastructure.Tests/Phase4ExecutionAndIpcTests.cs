using System.Security.Cryptography;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class Phase4ExecutionAndIpcTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase4ExecutionAndIpcTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RolloutBay-P4-Exec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task ProcessJobRunner_ExecutesAndEnforcesTimeout()
    {
        var psExe = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");

        var runner = new ProcessJobRunner();

        var okResult = await runner.RunAsync(new ProcessExecutionRequest(
            FileName: psExe,
            Arguments: ["-NoProfile", "-NonInteractive", "-Command", "exit 3010"],
            TimeoutSeconds: 15));

        Assert.False(okResult.TimedOut);
        Assert.Equal(3010, okResult.ExitCode);

        var timeoutResult = await runner.RunAsync(new ProcessExecutionRequest(
            FileName: psExe,
            Arguments: ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30"],
            TimeoutSeconds: 1));

        Assert.True(timeoutResult.TimedOut);
    }

    [Fact]
    public async Task MsiInstallerAdapter_RetriesOn1618AndClassifies3010()
    {
        var exitCodes = new Queue<int>([1618, 3010]);
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult(exitCodes.Dequeue(), false, string.Empty, string.Empty, TimeSpan.FromMilliseconds(20)));
        var adapter = new MsiInstallerAdapter(runner, maxBusyRetries: 2, busyRetryDelay: TimeSpan.FromMilliseconds(10));

        var pkg = new PackageDefinition
        {
            Id = "chrome-msi",
            DisplayName = "Chrome",
            Version = "131.0",
            InstallerType = InstallerType.Msi,
            SilentArguments = ["/qn", "/norestart"],
            SuccessExitCodes = [0],
            RebootRequiredExitCodes = [3010]
        };

        var outcome = await adapter.InstallAsync(pkg, @"C:\staging\chrome.msi", InstallMode.OfflineOnly);

        Assert.Equal(2, runner.Requests.Count);
        Assert.Equal(InstallStatus.SucceededRebootRequired, outcome.Status);
        Assert.Equal(3010, outcome.ExitCode);
        Assert.Contains("/i", runner.Requests[0].Arguments);
    }

    [Fact]
    public async Task OdtInstallerAdapter_ValidatesXmlAndBlocksDtdInjection()
    {
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult(0, false, string.Empty, string.Empty, TimeSpan.FromMilliseconds(10)));
        var adapter = new OdtInstallerAdapter(runner);
        var setupExe = Path.Combine(_tempRoot, "setup.exe");
        await File.WriteAllTextAsync(setupExe, "stub");

        var pkg = new PackageDefinition
        {
            Id = "office-odt",
            DisplayName = "Microsoft Office",
            Version = "2024",
            InstallerType = InstallerType.Odt,
            SilentArguments = ["/configure", "Configuration.xml"]
        };

        // DTD injection attempt must be blocked.
        var xmlPath = Path.Combine(_tempRoot, "Configuration.xml");
        await File.WriteAllTextAsync(xmlPath, "<!DOCTYPE foo [<!ENTITY xxe 'bad'>]><Configuration></Configuration>");
        var blocked = await adapter.InstallAsync(pkg, setupExe, InstallMode.OfflineOnly);
        Assert.Equal(InstallStatus.Failed, blocked.Status);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, blocked.ErrorCategory);
        Assert.Empty(runner.Requests);

        // Valid ODT XML succeeds.
        await File.WriteAllTextAsync(xmlPath, "<Configuration><Add OfficeClientEdition=\"64\" /></Configuration>");
        var ok = await adapter.InstallAsync(pkg, setupExe, InstallMode.OfflineOnly);
        Assert.Equal(InstallStatus.Succeeded, ok.Status);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task MsixPowerShellAndWinGetAdapters_EnforceSafeArguments()
    {
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult(0, false, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5)));

        // MSIX PerMachine vs PerUser
        var msixAdapter = new MsixInstallerAdapter(runner);
        var msixMachine = new PackageDefinition { Id = "wa", DisplayName = "WhatsApp", InstallerType = InstallerType.MsixBundle, Scope = InstallScope.PerMachine };
        var msixUser = new PackageDefinition { Id = "wa", DisplayName = "WhatsApp", InstallerType = InstallerType.MsixBundle, Scope = InstallScope.PerUser };

        await msixAdapter.InstallAsync(msixMachine, @"C:\staging\wa.msixbundle", InstallMode.OfflineOnly);
        await msixAdapter.InstallAsync(msixUser, @"C:\staging\wa.msixbundle", InstallMode.OfflineOnly);

        Assert.Contains("Add-AppxProvisionedPackage", runner.Requests[0].Arguments[^1], StringComparison.Ordinal);
        Assert.Contains("Add-AppxPackage", runner.Requests[1].Arguments[^1], StringComparison.Ordinal);

        // PowerShell rejects non-.ps1
        var psAdapter = new PowerShellInstallerAdapter(runner);
        var psPkg = new PackageDefinition { Id = "script", DisplayName = "Script", InstallerType = InstallerType.PowerShellScript };
        var badExt = await psAdapter.InstallAsync(psPkg, @"C:\staging\evil.exe", InstallMode.OfflineOnly);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, badExt.ErrorCategory);

        // WinGet rejects command-injection ID
        var wgAdapter = new WinGetInstallerAdapter(runner);
        var badWg = new PackageDefinition
        {
            Id = "wg-bad",
            DisplayName = "Bad",
            InstallerType = InstallerType.WinGet,
            Source = new PackageSource { WingetId = "7zip.7zip & calc.exe" }
        };
        var badWgResult = await wgAdapter.InstallAsync(badWg, string.Empty, InstallMode.OnlineOnly);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, badWgResult.ErrorCategory);
    }

    [Fact]
    public void InstalledSoftwareDetector_DetectsFileVersionAndEvaluatesVersions()
    {
        var notepadPath = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "notepad.exe");
        var detector = new InstalledSoftwareDetector();

        var found = detector.Detect(new DetectionRule { Type = DetectionType.FileVersion, Target = notepadPath, MinVersion = "1.0" });
        var tooHigh = detector.Detect(new DetectionRule { Type = DetectionType.FileVersion, Target = notepadPath, MinVersion = "999.0" });

        Assert.True(found.IsInstalled);
        Assert.False(tooHigh.IsInstalled);
        Assert.True(InstalledSoftwareDetector.IsVersionSatisfied("14.42.34433", "14.42"));
        Assert.False(InstalledSoftwareDetector.IsVersionSatisfied("2.9", "2.10"));
        Assert.True(InstalledSoftwareDetector.MatchesWildcard("7-Zip 26.06 (x64)", "7-Zip*"));
    }

    [Fact]
    public async Task NamedPipeIpc_AuthenticatesValidNonce_AndRejectsInvalidNonce()
    {
        var sessionId = Guid.NewGuid();
        var pipeName = "RolloutBay-Test-" + Guid.NewGuid().ToString("N");
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var currentPid = System.Environment.ProcessId;

        var server = new NamedPipeIpcServer(pipeName, sessionId, nonce, expectedClientPid: currentPid);
        var client = new NamedPipeIpcClient();

        var expectedOutcome = new InstallOutcome(
            "7zip-x64", "7-Zip", "26.06", InstallStatus.Succeeded, InstallMode.OfflineOnly,
            0, ErrorCategory.None, "Installed via IPC.", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var serverTask = server.ServeSingleSessionAsync(async (req, emit, _, _) =>
        {
            Assert.Equal(sessionId, req.SessionId);
            await emit(expectedOutcome);
        });

        var streamed = new List<InstallOutcome>();
        var progress = new SyncProgress<InstallOutcome>(o => streamed.Add(o));

        var batchRequest = new IpcExecuteBatchRequest(
            sessionId, InstallMode.OfflineOnly, [new PackageDefinition { Id = "7zip-x64", DisplayName = "7-Zip", Version = "26.06" }],
            new Dictionary<string, string>());

        var results = await client.ExecuteBatchAsync(pipeName, sessionId, nonce, batchRequest, progress);
        await serverTask;

        Assert.Single(results);
        Assert.Single(streamed);
        Assert.Equal("7zip-x64", results[0].PackageId);

        // Unauthorized nonce rejection test
        var badPipe = "RolloutBay-BadNonce-" + Guid.NewGuid().ToString("N");
        var badServer = new NamedPipeIpcServer(badPipe, sessionId, nonce, expectedClientPid: currentPid);
        var badServerTask = badServer.ServeSingleSessionAsync((_, _, _, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            client.ExecuteBatchAsync(badPipe, sessionId, "wrong-nonce", batchRequest));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => badServerTask);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup races.
        }
    }

    private sealed class FakeProcessRunner(Func<ProcessExecutionRequest, ProcessExecutionResult> handler) : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
