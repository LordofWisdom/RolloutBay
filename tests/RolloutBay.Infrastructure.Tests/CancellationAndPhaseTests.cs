using Xunit;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>Cancelling a session, mixed elevated/per-user ordering, and the elevated worker loop.</summary>
public sealed class CancellationAndPhaseTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "RB-Cancel-" + Guid.NewGuid().ToString("N"));

    public CancellationAndPhaseTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    // ==================== SESSION ====================

    [Fact]
    public async Task PerUserPrerequisite_IsInstalledBeforeTheElevatedPackageThatNeedsIt()
    {
        var order = new List<string>();
        var summary = await RunSessionAsync(
            [WinGet("tool", elevated: true, "runtime"), WinGet("runtime", elevated: false)],
            new FakeExecutor(p => { order.Add(p.Id); return InstallStatus.Succeeded; }),
            new FakeAdapter((p, _) => { order.Add(p.Id); return Task.FromResult(InstallStatus.Succeeded); }));

        Assert.Equal(["runtime", "tool"], order);
        Assert.Equal(2, summary.SucceededCount);
    }

    [Fact]
    public async Task FailedPerUserPrerequisite_SkipsTheElevatedPackage_WithoutAskingForElevation()
    {
        var executor = new FakeExecutor(_ => InstallStatus.Succeeded);
        var summary = await RunSessionAsync(
            [WinGet("tool", elevated: true, "runtime"), WinGet("runtime", elevated: false)],
            executor,
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Failed)));

        Assert.Equal(0, executor.Batches);
        Assert.Equal(InstallStatus.SkippedDependencyFailed, summary.Outcomes.Single(o => o.PackageId == "tool").Status);
    }

    [Fact]
    public async Task CancelDuringPerUserInstall_ReturnsACompleteSummary()
    {
        using var cts = new CancellationTokenSource();
        var adapter = new FakeAdapter(async (_, ct) =>
        {
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return InstallStatus.Succeeded;
        });

        var summary = await RunSessionAsync(
            [WinGet("a", elevated: false), WinGet("b", elevated: false)], new FakeExecutor(_ => InstallStatus.Succeeded), adapter, cancellationToken: cts.Token);

        Assert.Equal(CancelledOutcomes.WhileRunningMessage, summary.Outcomes.Single(o => o.PackageId == "a").Message);
        Assert.Equal(CancelledOutcomes.NotStartedMessage, summary.Outcomes.Single(o => o.PackageId == "b").Message);
        Assert.All(summary.Outcomes, o => Assert.Equal(InstallStatus.Cancelled, o.Status));
    }

    [Fact]
    public async Task BrokenWorkerConnection_KeepsReceivedResults_AndMarksTheRestAsFailed()
    {
        var executor = new FakeExecutor(p => p.Id == "b" ? throw new IOException("pipe broken") : InstallStatus.Succeeded);

        var summary = await RunSessionAsync(
            [WinGet("a", elevated: true), WinGet("b", elevated: true), WinGet("c", elevated: false)],
            executor,
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)));

        Assert.Equal(InstallStatus.Succeeded, summary.Outcomes.Single(o => o.PackageId == "a").Status);
        Assert.Contains("pipe broken", summary.Outcomes.Single(o => o.PackageId == "b").Message, StringComparison.Ordinal);
        Assert.Equal(InstallStatus.Succeeded, summary.Outcomes.Single(o => o.PackageId == "c").Status);
    }

    [Fact]
    public async Task DeclinedElevation_IsNotAskedAgainInTheSameSession()
    {
        // m0 -> u1 -> m2 needs two elevated phases; UAC is declined in the first one.
        var executor = new FakeExecutor(p => p.Id == "m1" ? InstallStatus.Cancelled : InstallStatus.Succeeded);
        var summary = await RunSessionAsync(
            [WinGet("m1", elevated: true), WinGet("m0", elevated: true), WinGet("u1", elevated: false, "m0"), WinGet("m2", elevated: true, "u1")],
            executor,
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)));

        Assert.Equal(1, executor.Batches);
        Assert.Equal(ErrorCategory.ElevationDenied, summary.Outcomes.Single(o => o.PackageId == "m2").ErrorCategory);
    }

    // ==================== WHAT IS HAPPENING RIGHT NOW (display only) ====================

    [Fact]
    public async Task Session_ReportsPreparing_Approval_AndTheRunningPackage_InOrder()
    {
        var activity = new Recorder();

        await RunSessionAsync(
            [WinGet("machine", elevated: true), WinGet("user", elevated: false)],
            new FakeExecutor(_ => InstallStatus.Succeeded),
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)),
            activity: activity);

        Assert.Equal(
            [
                new InstallActivity(InstallActivityKind.Preparing, "machine"),
                new InstallActivity(InstallActivityKind.Preparing, "user"),
                new InstallActivity(InstallActivityKind.AwaitingApproval),
                new InstallActivity(InstallActivityKind.Installing, "machine"),
                new InstallActivity(InstallActivityKind.Installing, "user")
            ],
            activity.Items);
    }

    [Fact]
    public async Task Session_DoesNotAnnounceApprovalAgain_AfterItWasDeclined()
    {
        var activity = new Recorder();

        await RunSessionAsync(
            [WinGet("m1", elevated: true), WinGet("u1", elevated: false), WinGet("m2", elevated: true, "u1")],
            new FakeExecutor(_ => InstallStatus.Cancelled),
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)),
            activity: activity);

        Assert.Single(activity.Items, a => a.Kind == InstallActivityKind.AwaitingApproval);
    }

    [Fact]
    public async Task Worker_AnnouncesEachPackageItWorksOn_ThroughThePipe()
    {
        var order = new List<string>();
        var adapter = new FakeAdapter((p, _) => Task.FromResult(p.Id == "second" ? InstallStatus.Failed : InstallStatus.Succeeded));

        await RunThroughPipeAsync(adapter, ["first", "second", "third"], new Recorder(a => order.Add($"start {a.PackageId}")), o => order.Add($"end {o.PackageId}"));

        Assert.Equal(["start first", "end first", "start second", "end second", "start third", "end third"], order);
    }

    [Fact]
    public async Task Worker_DoesNotAnnounceAPackageItSkips()
    {
        var started = new List<string>();

        await Worker(new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Failed))).ExecuteInstallBatchAsync(
            new IpcExecuteBatchRequest(Guid.NewGuid(), InstallMode.OnlineOnly, [WinGet("base", true), WinGet("child", true, "base")], new Dictionary<string, string>()),
            _ => Task.CompletedTask,
            id => { started.Add(id); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal(["base"], started);
    }

    // ==================== PIPE + WORKER LOOP ====================

    [Fact]
    public async Task CancelReachesTheWorker_StopsTheRunningInstaller_AndStillReturnsItsOutcome()
    {
        using var cts = new CancellationTokenSource();
        var running = new TaskCompletionSource();
        var stopped = false;
        var adapter = new FakeAdapter(async (p, ct) =>
        {
            if (p.Id == "first") return InstallStatus.Succeeded;
            running.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                stopped = true;
            }

            return InstallStatus.Succeeded;
        });

        var call = RunThroughPipeAsync(adapter, ["first", "second", "third"], cancellationToken: cts.Token);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        var outcomes = await call.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(stopped);
        Assert.Equal(["first", "second"], outcomes.Select(o => o.PackageId));
        Assert.Equal(CancelledOutcomes.WhileRunningMessage, outcomes[1].Message);
    }

    [Fact]
    public async Task WorkerLoop_RejectsAnUntrustedFile_AndContinuesWithTheNextPackage()
    {
        var file = Path.Combine(_tempDir, "setup.exe");
        await File.WriteAllTextAsync(file, "unsigned");
        var installed = new List<string>();
        var bad = new PackageDefinition { Id = "bad", InstallerType = InstallerType.ExeCustom, Source = new PackageSource { RelativePath = "setup.exe" } };
        var emitted = new List<InstallOutcome>();

        await Worker(new FakeAdapter((p, _) => { installed.Add(p.Id); return Task.FromResult(InstallStatus.Succeeded); })).ExecuteInstallBatchAsync(
            new IpcExecuteBatchRequest(Guid.NewGuid(), InstallMode.OnlineOnly, [bad, WinGet("child", true, "bad"), WinGet("good", true)], new Dictionary<string, string> { ["bad"] = file }),
            o => { emitted.Add(o); return Task.CompletedTask; },
            _ => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal(["good"], installed);
        Assert.Equal(
            [InstallStatus.Failed, InstallStatus.SkippedDependencyFailed, InstallStatus.Succeeded],
            emitted.Select(o => o.Status));
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, emitted[0].ErrorCategory);
    }

    [Fact]
    public void ElevatedStagingFolder_IsUnpredictable_AndClosedToStandardUsers()
    {
        var security = StagingManager.CreateAdminOnlySecurity();
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        Assert.NotEqual(StagingManager.CreateElevatedDirectoryName(), StagingManager.CreateElevatedDirectoryName());
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(admins, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.All(
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            r => Assert.Contains((SecurityIdentifier)r.IdentityReference, new[] { admins, system }));
    }

    // ==================== WINGET ====================

    [Theory]
    [InlineData(InstallScope.PerMachine, false, "machine")]
    [InlineData(InstallScope.PerUser, false, "user")]
    [InlineData(InstallScope.PerMachine, true, null)]
    public async Task WinGetInstall_RequestsOnlyASupportedScope_FromTheOfficialSource(InstallScope scope, bool undeclared, string? expected)
    {
        var runner = new FakeRunner(_ => string.Empty);
        var package = new PackageDefinition { Id = "x", Scope = scope, Source = new PackageSource { WingetId = "Vendor.App", WingetScopeUndeclared = undeclared } };

        await new WinGetInstallerAdapter(runner).InstallAsync(package, string.Empty, InstallMode.OnlineOnly);

        var args = runner.Requests.Single().Arguments.ToList();
        Assert.Equal("winget", args[args.IndexOf("--source") + 1]);
        Assert.Equal(expected, args.Contains("--scope") ? args[args.IndexOf("--scope") + 1] : null);
    }

    [Fact]
    public async Task WinGetInstall_WithoutATrustedExecutable_FailsInsteadOfSearchingPath()
    {
        var runner = new FakeRunner(_ => string.Empty);
        var outcome = await new WinGetInstallerAdapter(runner, wingetExecutable: null).InstallAsync(WinGet("x", true), string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(InstallStatus.Failed, outcome.Status);
        Assert.Empty(runner.Requests);
    }

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1", true)]
    [InlineData(@"C:\Program Files\WindowsApps\..\Evil", false)]
    [InlineData(@"C:\Users\x\AppData\Local\Microsoft\WindowsApps", false)]
    public void WinGetLocator_AcceptsOnlyTheProtectedPackageFolder(string directory, bool expected) =>
        Assert.Equal(expected, WinGetLocator.IsProtectedPackageDirectory(directory, @"C:\Program Files\WindowsApps"));

    [Theory]
    [InlineData("machine", null)]
    [InlineData("user", OnlineCatalogEntry.UserScope)]
    [InlineData("none", OnlineCatalogEntry.UndeclaredScope)]
    public async Task ScopeLookup_ReadsWhichScopeHasAnInstaller(string available, string? expected)
    {
        var runner = new FakeRunner(r => r.Arguments.Contains(available) ? "Installer SHA256: " + new string('a', 64) : "No applicable installer found");

        Assert.Equal(expected, await new WinGetCatalogSearchService(runner).ResolveInstallScopeAsync("Vendor.App"));
    }

    [Fact]
    public void PerUserCatalogEntry_IsNotSentToTheElevatedWorker()
    {
        var entry = WinGetCatalogSearchService.GetCuratedOfficeDatabase().Single(e => e.WingetId == "Discord.Discord");
        var package = WinGetCatalogSearchService.ToPackageDefinition(entry);

        Assert.False(ExecutionPhasePlanner.RunsElevated(package));
    }

    [Fact]
    public async Task WorkerLoop_VerifiesFiles_WhateverTheUnelevatedCallerAsksFor()
    {
        var file = Path.Combine(_tempDir, "setup.exe");
        await File.WriteAllTextAsync(file, "unsigned");
        var emitted = new List<InstallOutcome>();

        await Worker(new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded))).ExecuteInstallBatchAsync(
            new IpcExecuteBatchRequest(Guid.NewGuid(), InstallMode.OnlineOnly, [Exe("bad")], new Dictionary<string, string> { ["bad"] = file }),
            o => { emitted.Add(o); return Task.CompletedTask; },
            _ => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, Assert.Single(emitted).ErrorCategory);
    }

    [Fact]
    public async Task WorkerLoop_CancelDuringVerification_DoesNotStartTheInstaller()
    {
        using var cts = new CancellationTokenSource();
        var file = Path.Combine(_tempDir, "setup.exe");
        await File.WriteAllTextAsync(file, "signed");
        var started = false;
        var emitted = new List<InstallOutcome>();
        var worker = Worker(
            new FakeAdapter((_, _) => { started = true; return Task.FromResult(InstallStatus.Succeeded); }),
            new CancellingVerifier(cts));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.ExecuteInstallBatchAsync(
            new IpcExecuteBatchRequest(Guid.NewGuid(), InstallMode.OnlineOnly, [Exe("app")], new Dictionary<string, string> { ["app"] = file }),
            o => { emitted.Add(o); return Task.CompletedTask; },
            _ => Task.CompletedTask,
            cts.Token));

        Assert.False(started);
        Assert.Empty(emitted);
    }

    [Fact]
    public async Task ClosedDesktop_LetsTheRunningInstallFinish_AndStartsNoOther()
    {
        var running = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var finished = new List<string>();
        var adapter = new FakeAdapter(async (p, ct) =>
        {
            running.TrySetResult();
            await release.Task.WaitAsync(ct);
            finished.Add(p.Id);
            return InstallStatus.Succeeded;
        });
        var sessionId = Guid.NewGuid();
        var pipe = "RolloutBay-Test-" + Guid.NewGuid().ToString("N");
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var server = new NamedPipeIpcServer(pipe, sessionId, nonce, System.Environment.ProcessId)
            .ServeSingleSessionAsync(Worker(adapter).ExecuteInstallBatchAsync, CancellationToken.None);

        await using (var client = new System.IO.Pipes.NamedPipeClientStream(".", pipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous))
        {
            await client.ConnectAsync(5000);
            await SendAsync(client, new IpcHandshakeRequest(sessionId, nonce));
            await SendAsync(client, new { sessionId, mode = 0, orderedPackages = new[] { WinGet("first", true), WinGet("second", true) }, packageSourcePaths = new Dictionary<string, string>() });
            await running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await Task.Delay(300);
        release.SetResult();
        await Record.ExceptionAsync(() => server.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(server.IsCompleted);
        Assert.Equal(["first"], finished);
    }

    [Fact]
    public async Task Uninstall_InTheElevatedWorker_RefusesACommandTheUserCanEdit()
    {
        var runner = new FakeRunner(_ => string.Empty);
        var record = new InstalledApplicationRecord("App", "1.0", null, Path.Combine(System.Environment.SystemDirectory, "where.exe"), null, false, null, IsPerUser: true);

        var outcome = await new SoftwareUninstallService(runner, allowPerUserRecords: false, _ => record).UninstallPackageAsync(WinGet("app", true));

        Assert.Equal(ErrorCategory.SecurityPolicyViolation, outcome.ErrorCategory);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task LostWorkerAfterCancel_DoesNotClaimThatTheRunningPackageNeverStarted()
    {
        using var cts = new CancellationTokenSource();
        var executor = new FakeExecutor(p =>
        {
            if (p.Id == "a") return InstallStatus.Succeeded;
            cts.Cancel();
            throw new IOException("pipe broken");
        });

        var summary = await RunSessionAsync(
            [WinGet("a", elevated: true), WinGet("b", elevated: true), WinGet("c", elevated: true)],
            executor,
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)),
            cancellationToken: cts.Token);

        Assert.Equal(CancelledOutcomes.UnknownStateMessage, summary.Outcomes.Single(o => o.PackageId == "b").Message);
        Assert.Equal(CancelledOutcomes.NotStartedMessage, summary.Outcomes.Single(o => o.PackageId == "c").Message);
    }

    [Fact]
    public async Task ConnectionLostWithoutAStop_OnlyTheRunningPackageIsUncertain()
    {
        var executor = new FakeExecutor(p => p.Id == "b" ? throw new IOException("pipe broken") : InstallStatus.Succeeded);

        var summary = await RunSessionAsync(
            [WinGet("a", elevated: true), WinGet("b", elevated: true), WinGet("c", elevated: true)],
            executor,
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)));

        Assert.Equal(InstallStatus.Succeeded, summary.Outcomes.Single(o => o.PackageId == "a").Status);
        Assert.Equal(InstallStatus.Failed, summary.Outcomes.Single(o => o.PackageId == "b").Status);
        var waiting = summary.Outcomes.Single(o => o.PackageId == "c");
        Assert.Equal(InstallStatus.Cancelled, waiting.Status);
        Assert.Equal(CancelledOutcomes.ConnectionLostMessage, waiting.Message);
    }

    [Fact]
    public async Task AppThatTheScreenShowsAsInstalled_IsNotInstalledAgain()
    {
        var executor = new FakeExecutor(_ => InstallStatus.Succeeded);
        var app = WinGet("a", elevated: true);

        var summary = await RunSessionAsync([app], executor, new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)), detector: new FoundByName());

        Assert.Equal(InstallStatus.SkippedAlreadyInstalled, Assert.Single(summary.Outcomes).Status);
        Assert.Equal(0, executor.Batches);
    }

    [Fact]
    public async Task IncompatiblePrerequisite_BlocksThePackageThatNeedsIt()
    {
        var runtime = new PackageDefinition
        {
            Id = "runtime", DisplayName = "runtime", InstallerType = InstallerType.WinGet, Scope = InstallScope.PerUser, RequiresElevation = false,
            Architectures = ["arm64"], Source = new PackageSource { WingetId = "Vendor.runtime", OfflineSupported = false, OnlineSupported = true }
        };

        var summary = await RunSessionAsync(
            [WinGet("tool", elevated: false, "runtime"), runtime],
            new FakeExecutor(_ => InstallStatus.Succeeded),
            new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)));

        Assert.Equal(InstallStatus.SkippedDependencyFailed, summary.Outcomes.Single(o => o.PackageId == "tool").Status);
    }

    [Fact]
    public async Task UnusableStagingFolder_IsReportedPerPackage_InsteadOfAbortingTheSession()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "staging"), "a file, not a folder");

        var summary = await RunSessionAsync(
            [WinGet("a", elevated: false)], new FakeExecutor(_ => InstallStatus.Succeeded), new FakeAdapter((_, _) => Task.FromResult(InstallStatus.Succeeded)));

        Assert.Equal(InstallStatus.Failed, Assert.Single(summary.Outcomes).Status);
    }

    [Fact]
    public void PerUserStagingFolder_IsNotUnderAFolderOtherUsersCanCreate()
    {
        using var staging = new StagingManager(Guid.NewGuid(), enforceAdminOnlyAcl: false);

        Assert.StartsWith(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            staging.SessionStagingDirectory,
            StringComparison.OrdinalIgnoreCase);
    }

    // ==================== HELPERS ====================

    private static PackageDefinition Exe(string id) =>
        new() { Id = id, DisplayName = id, InstallerType = InstallerType.ExeCustom, Source = new PackageSource { RelativePath = "setup.exe" } };

    private static readonly System.Text.Json.JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

    private static async Task SendAsync(Stream stream, object message) =>
        await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(message, CamelCase) + "\n"));

    private sealed class CancellingVerifier(CancellationTokenSource cts) : IAuthenticodeVerifier
    {
        public AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null)
        {
            cts.Cancel();
            return new(true, 0, null, true, "Trusted");
        }
    }

    private static PackageDefinition WinGet(string id, bool elevated, params string[] prerequisites) => new()
    {
        Id = id,
        DisplayName = id,
        InstallerType = InstallerType.WinGet,
        Scope = elevated ? InstallScope.PerMachine : InstallScope.PerUser,
        RequiresElevation = elevated,
        Prerequisites = prerequisites,
        Source = new PackageSource { WingetId = "Vendor." + id, OfflineSupported = false, OnlineSupported = true }
    };

    private WorkerBatchExecutor Worker(IInstallerAdapter adapter, IAuthenticodeVerifier? authenticode = null) => new(
        new StagingManager(Guid.NewGuid(), Path.Combine(_tempDir, "staging"), enforceAdminOnlyAcl: false),
        new Sha256IntegrityVerifier(),
        authenticode ?? new AuthenticodeVerifier(),
        _ => new SoftwareDetectionResult(false, null, string.Empty),
        _ => adapter);

    private async Task<IReadOnlyList<InstallOutcome>> RunThroughPipeAsync(IInstallerAdapter adapter, string[] ids, IProgress<InstallActivity>? activity = null, Action<InstallOutcome>? onOutcome = null, CancellationToken cancellationToken = default)
    {
        var sessionId = Guid.NewGuid();
        var pipe = "RolloutBay-Test-" + Guid.NewGuid().ToString("N");
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var server = new NamedPipeIpcServer(pipe, sessionId, nonce, System.Environment.ProcessId)
            .ServeSingleSessionAsync(Worker(adapter).ExecuteInstallBatchAsync, CancellationToken.None);
        var outcomes = await new NamedPipeIpcClient().ExecuteBatchAsync(
            pipe,
            sessionId,
            nonce,
            new IpcExecuteBatchRequest(sessionId, InstallMode.OnlineOnly, ids.Select(i => WinGet(i, true)).ToList(), new Dictionary<string, string>()),
            new Direct(onOutcome ?? (_ => { })),
            activity,
            cancellationToken: cancellationToken);
        await server;
        return outcomes;
    }

    private async Task<InstallSessionSummary> RunSessionAsync(
        IReadOnlyList<PackageDefinition> catalog,
        IPrivilegeExecutor executor,
        IInstallerAdapter adapter,
        IProgress<InstallActivity>? activity = null,
        IInstalledSoftwareDetector? detector = null,
        CancellationToken cancellationToken = default)
    {
        using var logger = new RolloutBay.Infrastructure.Diagnostics.JsonlStructuredLogger(Path.Combine(_tempDir, "logs"));
        using var downloader = new SecureHttpDownloader();
        return await new DeploymentOrchestrator(
            new FakeEnvironment(),
            detector ?? new NothingInstalled(),
            new SourceSyncService(),
            downloader,
            executor,
            new Sha256IntegrityVerifier(),
            new AuthenticodeVerifier(),
            sid => new StagingManager(sid, Path.Combine(_tempDir, "staging"), enforceAdminOnlyAcl: false),
            _ => adapter,
            logger).ExecuteSessionAsync(
                catalog,
                catalog.Select(p => p.Id).ToList(),
                new AppSettings { LocalCacheDirectory = Path.Combine(_tempDir, "cache"), SourceLocations = [], EnableWinGetFallback = true },
                InstallMode.OnlineOnly,
                activity: activity,
                cancellationToken: cancellationToken);
    }

    private static InstallOutcome Outcome(PackageDefinition p, InstallStatus status, InstallMode mode)
    {
        var category = status == InstallStatus.Cancelled ? ErrorCategory.ElevationDenied : ErrorCategory.None;
        return new InstallOutcome(p.Id, p.DisplayName, p.Version, status, mode, 0, category, "fake", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    private sealed class Recorder(Action<InstallActivity>? onReport = null) : IProgress<InstallActivity>
    {
        public List<InstallActivity> Items { get; } = [];

        public void Report(InstallActivity value)
        {
            Items.Add(value);
            onReport?.Invoke(value);
        }
    }

    private sealed class Direct(Action<InstallOutcome> onReport) : IProgress<InstallOutcome>
    {
        public void Report(InstallOutcome value) => onReport(value);
    }

    private sealed class FakeExecutor(Func<PackageDefinition, InstallStatus> install) : IPrivilegeExecutor
    {
        public int Batches { get; private set; }

        public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(Guid sessionId, IReadOnlyList<PackageDefinition> orderedPackages, IReadOnlyDictionary<string, string> verifiedPackagePaths, InstallMode mode, IProgress<InstallOutcome>? progress = null, IProgress<InstallActivity>? activity = null, CancellationToken cancellationToken = default)
        {
            Batches++;
            var outcomes = new List<InstallOutcome>();
            foreach (var package in orderedPackages)
            {
                activity?.Report(new InstallActivity(InstallActivityKind.Installing, package.Id));
                var outcome = Outcome(package, install(package), mode);
                progress?.Report(outcome);
                outcomes.Add(outcome);
            }

            return Task.FromResult<IReadOnlyList<InstallOutcome>>(outcomes);
        }
    }

    private sealed class FakeAdapter(Func<PackageDefinition, CancellationToken, Task<InstallStatus>> install) : IInstallerAdapter
    {
        public bool CanHandle(InstallerType installerType) => true;

        public async Task<InstallOutcome> InstallAsync(PackageDefinition package, string verifiedFilePath, InstallMode mode, CancellationToken cancellationToken = default) =>
            Outcome(package, await install(package, cancellationToken), mode);
    }

    private sealed class FakeRunner(Func<ProcessExecutionRequest, string> output) : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ProcessExecutionResult(0, false, output(request), string.Empty, TimeSpan.Zero));
        }
    }

    private sealed class FakeEnvironment : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() => new("PC", @"CORP\user", "Windows 11", new Version(10, 0, 22631), "x64", false);
    }

    /// <summary>The detection rule does not match, but the app is found by its name.</summary>
    private sealed class FoundByName : IInstalledSoftwareDetector
    {
        public SoftwareDetectionResult Detect(DetectionRule rule) => new(false, null, "Not installed");

        public SoftwareDetectionResult DetectPackage(PackageDefinition package) => new(true, "1.0", "Found by name");
    }

    private sealed class NothingInstalled : IInstalledSoftwareDetector
    {
        public SoftwareDetectionResult Detect(DetectionRule rule) => new(false, null, "Not installed");
    }
}
