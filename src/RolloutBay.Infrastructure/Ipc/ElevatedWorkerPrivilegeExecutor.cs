using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Infrastructure.Ipc;

/// <summary>
/// Launches the elevated <c>RolloutBay.Worker.exe</c> once per session using a single UAC prompt
/// (<c>Verb = "runas"</c>, supporting Azure Entra ID / AD Over-the-Shoulder admin elevation),
/// authenticates over an ACL-hardened Named Pipe with a single-use cryptographic nonce,
/// and streams live installation or uninstallation outcomes back to the caller.
/// </summary>
public sealed class ElevatedWorkerPrivilegeExecutor : IPrivilegeExecutor
{
    private const int ErrorCancelledByUser = 1223;

    private readonly string _workerExecutablePath;
    private readonly NamedPipeIpcClient _ipcClient;

    public ElevatedWorkerPrivilegeExecutor(
        string workerExecutablePath,
        NamedPipeIpcClient? ipcClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerExecutablePath);

        _workerExecutablePath = Path.GetFullPath(workerExecutablePath);
        _ipcClient = ipcClient ?? new NamedPipeIpcClient();
    }

    public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(
        Guid sessionId,
        IReadOnlyList<PackageDefinition> orderedPackages,
        IReadOnlyDictionary<string, string> verifiedPackagePaths,
        InstallMode mode,
        IProgress<InstallOutcome>? progress = null,
        IProgress<InstallActivity>? activity = null,
        CancellationToken cancellationToken = default) =>
        ExecuteWorkerOperationAsync(
            sessionId,
            orderedPackages,
            verifiedPackagePaths,
            mode,
            WorkerBatchOperation.Install,
            progress,
            activity,
            cancellationToken);

    public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedUninstallBatchAsync(
        Guid sessionId,
        IReadOnlyList<PackageDefinition> packagesToUninstall,
        IReadOnlyDictionary<string, string> uninstallTargets,
        IProgress<InstallOutcome>? progress = null,
        CancellationToken cancellationToken = default) =>
        ExecuteWorkerOperationAsync(
            sessionId,
            packagesToUninstall,
            new Dictionary<string, string>(),
            InstallMode.OfflineOnly,
            WorkerBatchOperation.Uninstall,
            progress,
            activity: null,
            cancellationToken,
            uninstallTargets: uninstallTargets);

    public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedUpdateBatchAsync(
        IReadOnlyList<AvailableUpdate> updates,
        IProgress<InstallOutcome>? progress = null,
        IProgress<InstallActivity>? activity = null,
        CancellationToken cancellationToken = default) =>
        ExecuteWorkerOperationAsync(
            Guid.NewGuid(),
            updates.Select(WorkerBatchExecutor.ToPackage).ToList(),
            new Dictionary<string, string>(),
            InstallMode.OnlineOnly,
            WorkerBatchOperation.Update,
            progress,
            activity,
            cancellationToken);

    /// <summary>Switches the updates that Windows installs by itself on or off.</summary>
    public async Task<InstallOutcome?> ConfigureUpdatesAsync(UpdateInstruction instruction)
    {
        var outcomes = await ExecuteWorkerOperationAsync(
            Guid.NewGuid(),
            [new PackageDefinition { Id = AutomaticUpdateService.OutcomeId, DisplayName = "RolloutBay" }],
            new Dictionary<string, string>(),
            InstallMode.OnlineOnly,
            WorkerBatchOperation.ConfigureUpdates,
            progress: null,
            activity: null,
            CancellationToken.None,
            instruction).ConfigureAwait(false);
        return outcomes.Count > 0 ? outcomes[0] : null;
    }

    private async Task<IReadOnlyList<InstallOutcome>> ExecuteWorkerOperationAsync(
        Guid sessionId,
        IReadOnlyList<PackageDefinition> orderedPackages,
        IReadOnlyDictionary<string, string> verifiedPackagePaths,
        InstallMode mode,
        WorkerBatchOperation operation,
        IProgress<InstallOutcome>? progress,
        IProgress<InstallActivity>? activity,
        CancellationToken cancellationToken,
        UpdateInstruction? updateInstruction = null,
        IReadOnlyDictionary<string, string>? uninstallTargets = null)
    {
        ArgumentNullException.ThrowIfNull(orderedPackages);
        ArgumentNullException.ThrowIfNull(verifiedPackagePaths);

        if (orderedPackages.Count == 0)
        {
            return [];
        }

        if (!File.Exists(_workerExecutablePath))
        {
            throw new FileNotFoundException("RolloutBay.Worker executable not found.", _workerExecutablePath);
        }

        // Unique per batch: one session may need more than one elevated batch.
        var pipeName = $"RolloutBay-{sessionId:N}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var nonceFilePath = WriteProtectedNonceFile(sessionId, nonce);
        var currentPid = System.Environment.ProcessId;

        Process? workerProcess = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _workerExecutablePath,
                Arguments = $"--pipe {pipeName} --session {sessionId:D} --parent-pid {currentPid} --nonce-file \"{nonceFilePath}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            try
            {
                workerProcess = Process.Start(startInfo);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelledByUser)
            {
                var now = DateTimeOffset.UtcNow;
                return orderedPackages.Select(pkg => new InstallOutcome(
                    PackageId: pkg.Id,
                    PackageName: pkg.DisplayName,
                    Version: pkg.Version,
                    Status: InstallStatus.Cancelled,
                    Mode: mode,
                    ExitCode: null,
                    ErrorCategory: ErrorCategory.ElevationDenied,
                    Message: "Administrator elevation (UAC) was cancelled by the user.",
                    VerificationPassed: false,
                    StartedAtUtc: now,
                    FinishedAtUtc: now)).ToList();
            }

            if (workerProcess is null)
            {
                throw new InvalidOperationException("Failed to start elevated RolloutBay.Worker process.");
            }

            var request = new IpcExecuteBatchRequest(
                SessionId: sessionId,
                Mode: mode,
                OrderedPackages: orderedPackages,
                PackageSourcePaths: verifiedPackagePaths,
                Operation: operation,
                UpdateInstruction: updateInstruction,
                UninstallTargets: uninstallTargets);

            var outcomes = await _ipcClient.ExecuteBatchAsync(
                pipeName,
                sessionId,
                nonce,
                request,
                progress,
                activity,
                TimeSpan.FromSeconds(30),
                workerProcess.Id,
                cancellationToken).ConfigureAwait(false);

            // The outcomes are already complete, so a slow cleanup must not lose them.
            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await workerProcess.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The worker is still cleaning up its staging folder.
            }

            return outcomes;
        }
        finally
        {
            TryDeleteFile(nonceFilePath);
            workerProcess?.Dispose();
        }
    }

    private static string WriteProtectedNonceFile(Guid sessionId, string nonce)
    {
        var dir = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "RolloutBay",
            "ipc");
        Directory.CreateDirectory(dir);

        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException("IPC nonce directory must not be a symlink or junction.");
        }

        var filePath = Path.Combine(dir, $"nonce-{sessionId:N}.tmp");
        var nonceBytes = System.Text.Encoding.ASCII.GetBytes(nonce);

        if (OperatingSystem.IsWindows())
        {
            var dirSecurity = new DirectorySecurity();
            dirSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            using var identity = WindowsIdentity.GetCurrent();

            dirSecurity.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dirSecurity.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            if (identity.User is not null)
            {
                dirSecurity.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }

            try
            {
                new DirectoryInfo(dir).SetAccessControl(dirSecurity);
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort directory ACL when running under restricted profiles; file ACL below is atomic.
            }

            var fileSecurity = new FileSecurity();
            fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            fileSecurity.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
            fileSecurity.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, AccessControlType.Allow));
            if (identity.User is not null)
            {
                fileSecurity.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
            }

            // Zero-TOCTOU atomic file creation with exclusive ACL applied at creation time.
            var fileInfo = new FileInfo(filePath);
            using var fs = FileSystemAclExtensions.Create(
                fileInfo,
                FileMode.CreateNew,
                FileSystemRights.Write | FileSystemRights.Read,
                FileShare.None,
                256,
                FileOptions.WriteThrough,
                fileSecurity);
            fs.Write(nonceBytes, 0, nonceBytes.Length);
            fs.Flush();
        }
        else
        {
            using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(nonceBytes, 0, nonceBytes.Length);
        }

        return filePath;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup errors.
        }
    }
}
