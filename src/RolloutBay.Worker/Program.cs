using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Worker;

internal static class Program
{
    private const int ExitSuccess = 0;
    private const int ExitInvalidUsage = 2;
    private const int ExitElevationRequired = 5;
    private const int ExitAuthFailed = 1326;
    private const int ExitUnexpectedError = 1;

    public static async Task<int> Main(string[] args)
    {
        // Harden DLL search order immediately on process entry.
        _ = DllHardening.Apply();

        if (args is [UpdateTasks.AutomaticArgument])
        {
            return await RunScheduledUpdatesAsync().ConfigureAwait(false);
        }

        if (!TryParseArguments(args, out var pipeName, out var sessionId, out var parentPid, out var nonceFilePath))
        {
            Console.Error.WriteLine("Usage: RolloutBay.Worker --pipe <pipeName> --session <guid> [--parent-pid <pid>] [--nonce-file <path>]");
            return ExitInvalidUsage;
        }

        var env = SystemEnvironmentDetector.Detect();
        if (!env.IsElevated)
        {
            Console.Error.WriteLine("RolloutBay.Worker requires elevated administrator privileges.");
            return ExitElevationRequired;
        }

        if (string.IsNullOrWhiteSpace(nonceFilePath) || !File.Exists(nonceFilePath))
        {
            Console.Error.WriteLine("RolloutBay.Worker requires a valid single-use nonce file.");
            return ExitAuthFailed;
        }

        string nonce;
        try
        {
            var fullNoncePath = Path.GetFullPath(nonceFilePath);
            var nonceDir = Path.GetDirectoryName(fullNoncePath);
            if (!string.IsNullOrWhiteSpace(nonceDir) && Directory.Exists(nonceDir)
                && (File.GetAttributes(nonceDir) & FileAttributes.ReparsePoint) != 0)
            {
                Console.Error.WriteLine("Rejected symlink/junction in IPC nonce directory.");
                return ExitAuthFailed;
            }

            // The app deletes this file. An elevated delete in a user-writable folder could be redirected to another file.
            var attrs = File.GetAttributes(fullNoncePath);
            if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
            {
                Console.Error.WriteLine("Rejected symlink or directory passed as IPC nonce file.");
                return ExitAuthFailed;
            }

            var info = new FileInfo(fullNoncePath);
            if (info.Length is < 32 or > 256)
            {
                Console.Error.WriteLine("Rejected IPC nonce file with invalid size.");
                return ExitAuthFailed;
            }

            nonce = (await File.ReadAllTextAsync(fullNoncePath).ConfigureAwait(false)).Trim();

            if (nonce.Length != 64 || !nonce.All(Uri.IsHexDigit))
            {
                Console.Error.WriteLine("Rejected malformed 256-bit IPC nonce.");
                return ExitAuthFailed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Failed to read single-use IPC nonce: {ex.Message}");
            return ExitAuthFailed;
        }

        try
        {
            using var stagingManager = new StagingManager(sessionId, enforceAdminOnlyAcl: true);
            var integrityVerifier = new Sha256IntegrityVerifier();
            var authenticodeVerifier = new AuthenticodeVerifier();
            var softwareDetector = new InstalledSoftwareDetector(runsAsAdministrator: true);

            // Kernel-verified parent process user SID for Azure Entra ID / AD Over-the-Shoulder UAC elevation.
            var parentCallerSid = parentPid.HasValue
                ? ProcessIdentityInspector.TryGetProcessUserSid(parentPid.Value)
                : null;

            var server = new NamedPipeIpcServer(pipeName, sessionId, nonce, parentPid, parentCallerSid);
            await server.ServeSingleSessionAsync(
                async (batchRequest, emitOutcome, emitStarted, ct) =>
                {
                    if (batchRequest.Operation == WorkerBatchOperation.Uninstall)
                    {
                        await WorkerBatchExecutor.ExecuteUninstallBatchAsync(
                            new SoftwareUninstallService(new ProcessJobRunner(), allowPerUserRecords: false),
                            batchRequest,
                            emitOutcome,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (batchRequest.Operation == WorkerBatchOperation.Update)
                    {
                        var winget = WinGetLocator.FindProtectedExecutable();
                        await WorkerBatchExecutor.ExecuteUpdateBatchAsync(
                            new UpdateScanner(new ProcessJobRunner(), winget, onlyForEveryone: true),
                            new WinGetUpdater(new ProcessJobRunner(), winget, onlyForEveryone: true),
                            MachineUpdatePolicy.FindProblem,
                            batchRequest,
                            emitOutcome,
                            emitStarted,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (batchRequest.Operation == WorkerBatchOperation.ConfigureUpdates)
                    {
                        await emitOutcome(await CreateUpdateService().ConfigureAsync(
                            batchRequest.UpdateInstruction ?? UpdateInstruction.None, ct).ConfigureAwait(false)).ConfigureAwait(false);
                        return;
                    }

                    if (batchRequest.Operation != WorkerBatchOperation.Install)
                    {
                        throw new InvalidDataException("Unknown worker operation.");
                    }

                    // An elevated process must never look up winget.exe by name: PATH contains user-writable folders.
                    var adapterFactory = InstallerAdapterFactory.CreateDefault(
                        wingetExecutable: WinGetLocator.FindProtectedExecutable());
                    var executor = new WorkerBatchExecutor(
                        stagingManager,
                        integrityVerifier,
                        authenticodeVerifier,
                        softwareDetector.DetectPackage,
                        adapterFactory.Resolve);
                    await executor.ExecuteInstallBatchAsync(batchRequest, emitOutcome, emitStarted, ct).ConfigureAwait(false);
                }).ConfigureAwait(false);

            // Afterwards, because the desktop waits only a short time for the first answer.
            DeleteLeftovers();
            return ExitSuccess;
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"IPC authorization failure: {ex.Message}");
            return ExitAuthFailed;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Worker execution failed: {ex.Message}");
            return ExitUnexpectedError;
        }
    }

    private static void DeleteLeftovers()
    {
        try
        {
            ProtectedFolders.DeleteLeftovers(ProtectedFolders.Root, DateTimeOffset.UtcNow.AddDays(-7));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Old files must never stop an installation.
        }
    }

    private static AutomaticUpdateService CreateUpdateService() =>
        new(new ProcessJobRunner(), Environment.ProcessPath!, AutomaticUpdateService.DefaultStateFolder);

    /// <summary>Takes no input from the caller: the instruction comes from a folder that only administrators can change.</summary>
    private static async Task<int> RunScheduledUpdatesAsync()
    {
        if (!Environment.IsPrivilegedProcess)
        {
            return ExitElevationRequired;
        }

        try
        {
            var runner = new ProcessJobRunner();
            var winget = WinGetLocator.FindProtectedExecutable();
            var succeeded = await CreateUpdateService().RunScheduledAsync(
                new UpdateScanner(runner, winget, onlyForEveryone: true),
                new WinGetUpdater(runner, winget, onlyForEveryone: true)).ConfigureAwait(false);
            DeleteLeftovers();
            return succeeded ? ExitSuccess : ExitUnexpectedError;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathSecurityException)
        {
            return ExitUnexpectedError;
        }
    }

    private static bool TryParseArguments(
        string[] args,
        out string pipeName,
        out Guid sessionId,
        out int? parentPid,
        out string? nonceFilePath)
    {
        pipeName = string.Empty;
        sessionId = Guid.Empty;
        parentPid = null;
        nonceFilePath = null;

        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--pipe", StringComparison.Ordinal))
            {
                pipeName = args[i + 1];
            }
            else if (string.Equals(args[i], "--session", StringComparison.Ordinal))
            {
                _ = Guid.TryParse(args[i + 1], out sessionId);
            }
            else if (string.Equals(args[i], "--parent-pid", StringComparison.Ordinal)
                && int.TryParse(args[i + 1], out var parsedPid)
                && parsedPid > 0)
            {
                parentPid = parsedPid;
            }
            else if (string.Equals(args[i], "--nonce-file", StringComparison.Ordinal))
            {
                nonceFilePath = args[i + 1];
            }
        }

        return !string.IsNullOrWhiteSpace(pipeName)
            && !pipeName.Contains('\\', StringComparison.Ordinal)
            && !pipeName.Contains('/', StringComparison.Ordinal)
            && sessionId != Guid.Empty;
    }
}
