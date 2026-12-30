using System.Buffers.Binary;
using System.IO.Pipes;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Security;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>S16, S17, S26 and S27: who answers on the pipe, what a signature covers and which app is removed.</summary>
public sealed class SignatureAndWorkerIdentityTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("RolloutBay-Sig-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void SignedFile_IsTrusted_UntilSomebodyAddsDataBehindTheSignature()
    {
        var original = File.ReadAllBytes(typeof(object).Assembly.Location);
        var clean = Write("clean.dll", original);
        var padded = Write("padded.dll", AppendToSignatureBlock(original, new byte[16]));
        var changed = Write("changed.dll", AppendToSignatureBlock(original, [.. "payload!"u8, .. new byte[8]]));
        var verifier = new AuthenticodeVerifier();

        Assert.True(verifier.VerifyFile(clean).IsTrusted, verifier.VerifyFile(clean).Message);
        Assert.True(verifier.VerifyFile(padded).IsTrusted, "Zeros only fill the block and are common.");
        var result = verifier.VerifyFile(changed);
        Assert.False(result.IsTrusted);
        Assert.True(result.HasDataAfterSignature);
        // Windows itself accepts the changed file, which is why the app has to look.
        Assert.Equal(0, result.WinTrustStatusCode);

        // A second entry that only looks like a signature; Windows reads the first one and ignores the rest.
        byte[] second = [24, 0, 0, 0, 0, 2, 2, 0, 0x30, 14, .. "payload-here!!"u8];
        var smuggled = verifier.VerifyFile(Write("second.dll", AppendToSignatureBlock(original, second)));
        Assert.Equal(0, smuggled.WinTrustStatusCode);
        Assert.True(smuggled.HasDataAfterSignature);
    }

    [Fact]
    public void DataBehindTheSignature_IsOnlyReportedForTheRightPublisher()
    {
        var changed = Write("changed.dll", AppendToSignatureBlock(File.ReadAllBytes(typeof(object).Assembly.Location), "payload!"u8.ToArray()));

        // This mark allows the switch to WinGet, so a file of somebody else must not get it.
        var result = new AuthenticodeVerifier().VerifyFile(changed, "Somebody Else");
        Assert.False(result.IsTrusted);
        Assert.False(result.HasDataAfterSignature);
        Assert.False(result.PublisherMatches);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70)]
    [InlineData(400)]
    public void DamagedProgramFile_CountsAsChanged(int length)
    {
        var bytes = File.ReadAllBytes(typeof(object).Assembly.Location)[..length];
        Assert.Equal(length > 0, SignatureBlock.HasDataAfterSignature(Write("damaged.exe", bytes)));
    }

    [Fact]
    public void OtherFileTypes_HaveNoSuchBlock() =>
        Assert.False(SignatureBlock.HasDataAfterSignature(Write("setup.msi", [0xD0, 0xCF, 0x11, 0xE0, 1, 2, 3])));

    [Fact]
    public async Task TrustPolicy_PassesTheMarkOn()
    {
        var trust = await InstallerTrustPolicy.EvaluateAsync(
            Write("a.exe", [1]), new PackageSource { ExpectedPublisher = "Vendor" }, true, true, new Sha256IntegrityVerifier(), new PaddedSignature());

        Assert.False(trust.IsTrusted);
        Assert.True(trust.HasDataAfterSignature);
    }

    [Theory]
    [InlineData(unchecked((int)0x800B010C), true)]
    [InlineData(unchecked((int)0x80092010), true)]
    [InlineData(unchecked((int)0x800B010E), false)]
    [InlineData(unchecked((int)0x80092013), false)]
    [InlineData(unchecked((int)0x80092012), false)]
    [InlineData(unchecked((int)0x800B0111), true)]
    [InlineData(unchecked((int)0x800B0109), true)]
    [InlineData(0, false)]
    public void OnlyAnUnansweredQuestion_IsTolerated(int status, bool distrusted) =>
        Assert.Equal(distrusted, AuthenticodeVerifier.IsDistrusted(status));

    [Theory]
    [InlineData(unchecked((int)0x800B010A), true)]
    [InlineData(unchecked((int)0x800B0109), true)]
    [InlineData(unchecked((int)0x80096010), false)]
    [InlineData(unchecked((int)0x800B0100), false)]
    [InlineData(0, false)]
    public void OnlyAMissingCertificate_IsFetchedFromTheInternet(int status, bool missing) =>
        Assert.Equal(missing, AuthenticodeVerifier.IsCertificateMissing(status));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Client_TalksOnlyToTheWorkerItStarted(bool isWorker)
    {
        var name = "RolloutBay-Test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var received = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, leaveOpen: true);
                var line = await reader.ReadLineAsync();
                server.Disconnect();
                return line;
            }
            catch (IOException)
            {
                // The client can hang up before the server notices the connection.
                return null;
            }
        });

        var request = new IpcExecuteBatchRequest(Guid.NewGuid(), InstallMode.OfflineOnly, [], new Dictionary<string, string>());
        var error = await Record.ExceptionAsync(() => new NamedPipeIpcClient().ExecuteBatchAsync(
            name, request.SessionId, "the-secret", request, expectedServerPid: System.Environment.ProcessId + (isWorker ? 0 : 1)));

        Assert.Equal(isWorker, (await received)?.Contains("the-secret", StringComparison.Ordinal) ?? false);
        Assert.Equal(!isWorker, error!.Message.Contains("another process", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@"HKLM\Uninstall\App", InstallStatus.Succeeded)]
    [InlineData(@"HKLM\Uninstall\Other", InstallStatus.Failed)]
    [InlineData(null, InstallStatus.Failed)]
    public async Task Worker_RemovesOnlyTheAppThatWasConfirmed(string? confirmed, InstallStatus expected)
    {
        var uninstaller = Path.Combine(System.Environment.SystemDirectory, "msiexec.exe");
        var runner = new CountingRunner();
        InstalledApplicationRecord? Find(PackageDefinition _) => runner.Runs > 0
            // A second app with a similar name is no sign that the first one is still there.
            ? new InstalledApplicationRecord("App 2", "2", null, null, null, false, null, false, RegistryKey: @"HKLM\Uninstall\App2")
            : new InstalledApplicationRecord("App", "1", null, null, $"\"{uninstaller}\" /x {{11111111-2222-3333-4444-555555555555}}", true,
                "{11111111-2222-3333-4444-555555555555}", false, RegistryKey: @"HKLM\Uninstall\App");
        var request = new IpcExecuteBatchRequest(
            Guid.NewGuid(), InstallMode.OfflineOnly, [new PackageDefinition { Id = "app", DisplayName = "App" }], new Dictionary<string, string>(),
            WorkerBatchOperation.Uninstall,
            UninstallTargets: confirmed is null ? null : new Dictionary<string, string> { ["app"] = confirmed });

        var outcomes = new List<InstallOutcome>();
        await WorkerBatchExecutor.ExecuteUninstallBatchAsync(
            new SoftwareUninstallService(runner, allowPerUserRecords: false, Find),
            request,
            o => { outcomes.Add(o); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal(expected, outcomes.Single().Status);
        Assert.Equal(expected == InstallStatus.Succeeded ? 1 : 0, runner.Runs);
        if (expected == InstallStatus.Failed) Assert.Equal(ErrorCategory.SecurityPolicyViolation, outcomes.Single().ErrorCategory);
    }

    [Fact]
    public void Identity_NamesOneInstalledApp()
    {
        var app = new InstalledApplicationRecord("App", "1", null, null, null, false, null, false);
        Assert.Null(app.Identity);
        Assert.Equal(@"HKLM\x", (app with { RegistryKey = @"HKLM\x" }).Identity);
        Assert.Equal("Vendor.App_abc", (app with { AppxPackageFullName = "Vendor.App_1.0_x64__abc" }).Identity);

        var installed = InstalledSoftwareDetector.FindInstalledApplication(new DetectionRule { Type = DetectionType.RegistryUninstall, Target = "*" });
        if (installed is { IsPerUser: false }) Assert.StartsWith("HKEY_LOCAL_MACHINE\\", installed.Identity, StringComparison.Ordinal);
    }

    [Fact]
    public void Leftovers_AreNotTouched_InAFolderThatStandardUsersCanChange()
    {
        // This folder belongs to the test user, so somebody else could have put a trap into it.
        var old = Directory.CreateDirectory(Path.Combine(_folder, "Temp", "old")).FullName;
        ProtectedFolders.DeleteLeftovers(_folder, DateTimeOffset.UtcNow.AddDays(1));
        Assert.True(Directory.Exists(old));
        ProtectedFolders.DeleteLeftovers(Path.Combine(_folder, "missing"), DateTimeOffset.UtcNow);
    }

    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] AppendToSignatureBlock(byte[] file, byte[] extra)
    {
        var optional = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(0x3C)) + 24;
        var directory = optional + (BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(optional)) == 0x20B ? 144 : 128);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(directory));
        var size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(directory + 4));
        Assert.Equal(file.Length, offset + size);
        byte[] result = [.. file, .. extra];
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(directory + 4), size + extra.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(offset), size + extra.Length);
        return result;
    }

    private sealed class PaddedSignature : IAuthenticodeVerifier
    {
        public AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null) =>
            new(false, 0, "CN=Vendor", true, "Data after the signature.", HasDataAfterSignature: true);
    }

    private sealed class CountingRunner : IProcessRunner
    {
        public int Runs { get; private set; }

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Runs++;
            return Task.FromResult(new ProcessExecutionResult(0, false, string.Empty, string.Empty, TimeSpan.Zero));
        }
    }
}
