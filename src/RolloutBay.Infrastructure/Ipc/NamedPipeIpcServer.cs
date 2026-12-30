using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Ipc;

/// <summary>
/// ACL-hardened Named Pipe server for the elevated RolloutBay.Worker process.
/// Enforces caller PID verification (<c>GetNamedPipeClientProcessId</c>) and
/// constant-time cryptographic nonce authentication before accepting any batch payload.
/// </summary>
public sealed class NamedPipeIpcServer
{
    private const int MaxHandshakeLineChars = 16 * 1024;
    private const int MaxBatchLineChars = 4 * 1024 * 1024;
    private const int MaxControlLineChars = 256;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    private readonly string _pipeName;
    private readonly Guid _expectedSessionId;
    private readonly string _expectedNonce;
    private readonly int? _expectedClientPid;
    private readonly SecurityIdentifier? _allowedCallerSid;

    public NamedPipeIpcServer(
        string pipeName,
        Guid expectedSessionId,
        string expectedNonce,
        int? expectedClientPid = null,
        SecurityIdentifier? allowedCallerSid = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedNonce);
        if (expectedSessionId == Guid.Empty)
        {
            throw new ArgumentException("SessionId must not be empty.", nameof(expectedSessionId));
        }

        _pipeName = pipeName;
        _expectedSessionId = expectedSessionId;
        _expectedNonce = expectedNonce;
        _expectedClientPid = expectedClientPid;
        _allowedCallerSid = allowedCallerSid;
    }

    public async Task ServeSingleSessionAsync(
        Func<IpcExecuteBatchRequest, Func<InstallOutcome, Task>, Func<string, Task>, CancellationToken, Task> batchHandler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batchHandler);

        await using var serverStream = CreateHardenedServerStream(_pipeName, _allowedCallerSid);
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            // Without a limit, an elevated worker would stay alive forever if the desktop process went away.
            connectCts.CancelAfter(ConnectTimeout);
            await serverStream.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
        }

        if (_expectedClientPid.HasValue && OperatingSystem.IsWindows())
        {
            if (!GetNamedPipeClientProcessId(serverStream.SafePipeHandle, out var actualClientPid)
                || actualClientPid != (uint)_expectedClientPid.Value)
            {
                throw new UnauthorizedAccessException(
                    $"Named pipe caller PID verification failed. Expected {_expectedClientPid.Value}.");
            }
        }

        using var reader = new StreamReader(serverStream, new UTF8Encoding(false), leaveOpen: true);
        await using var writer = new StreamWriter(serverStream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true
        };

        // Step 1: Handshake & constant-time nonce validation (bounded size + strict timeout).
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeCts.CancelAfter(HandshakeTimeout);

        var handshakeLine = await ReadBoundedLineAsync(reader, MaxHandshakeLineChars, handshakeCts.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(handshakeLine))
        {
            throw new UnauthorizedAccessException("Empty IPC handshake payload.");
        }

        var handshake = JsonSerializer.Deserialize<IpcHandshakeRequest>(handshakeLine, IpcJson.Options);
        var authenticated = handshake is not null
            && handshake.SessionId == _expectedSessionId
            && ConstantTimeStringEquals(handshake.Nonce, _expectedNonce);

        if (!authenticated)
        {
            var rejected = new IpcHandshakeResponse(false, "IPC authentication failed.");
            await writer.WriteLineAsync(JsonSerializer.Serialize(rejected, IpcJson.Options)).ConfigureAwait(false);
            throw new UnauthorizedAccessException("IPC handshake rejected due to invalid session or nonce.");
        }

        var accepted = new IpcHandshakeResponse(true, "Authenticated.");
        await writer.WriteLineAsync(JsonSerializer.Serialize(accepted, IpcJson.Options)).ConfigureAwait(false);

        // Step 2: Receive batch execution request (bounded payload prevents OOM DoS).
        var batchLine = await ReadBoundedLineAsync(reader, MaxBatchLineChars, handshakeCts.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(batchLine))
        {
            throw new InvalidDataException("Empty IPC batch payload.");
        }

        var batchRequest = JsonSerializer.Deserialize<IpcExecuteBatchRequest>(batchLine, IpcJson.Options)
            ?? throw new InvalidDataException("Invalid IPC batch payload.");

        if (batchRequest.SessionId != _expectedSessionId)
        {
            throw new UnauthorizedAccessException("Batch SessionId does not match authenticated session.");
        }

        // Step 3: Execute batch and stream outcomes while listening for a cancel request.
        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var listenerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var cancelListener = ListenForCancelAsync(reader, batchCts, listenerCts.Token);
        try
        {
            await batchHandler(
                batchRequest,
                async outcome =>
                {
                    var ev = new IpcStreamEvent(IpcStreamEvent.OutcomeEvent, Outcome: outcome);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(ev, IpcJson.Options)).ConfigureAwait(false);
                },
                async packageId =>
                {
                    var ev = new IpcStreamEvent(IpcStreamEvent.StartedEvent, PackageId: packageId);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(ev, IpcJson.Options)).ConfigureAwait(false);
                },
                batchCts.Token).ConfigureAwait(false);

            var completed = new IpcStreamEvent(IpcStreamEvent.CompletedEvent, Message: "Batch execution completed.");
            await writer.WriteLineAsync(JsonSerializer.Serialize(completed, IpcJson.Options)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (batchCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var cancelled = new IpcStreamEvent(IpcStreamEvent.CompletedEvent, Message: "Batch cancelled by the user.");
            await writer.WriteLineAsync(JsonSerializer.Serialize(cancelled, IpcJson.Options)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorEvent = new IpcStreamEvent(IpcStreamEvent.ErrorEvent, Message: ex.Message);
            await writer.WriteLineAsync(JsonSerializer.Serialize(errorEvent, IpcJson.Options)).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await listenerCts.CancelAsync().ConfigureAwait(false);
            await cancelListener.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Only an explicit cancel message stops a running installer. A closed pipe (desktop process gone) does not:
    /// the current installer finishes, and the batch then ends because its outcome can no longer be delivered.
    /// </summary>
    private static async Task ListenForCancelAsync(StreamReader reader, CancellationTokenSource batchCts, CancellationToken cancellationToken)
    {
        try
        {
            while (await ReadBoundedLineAsync(reader, MaxControlLineChars, cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.Equals(line, IpcControlMessage.Cancel, StringComparison.Ordinal))
                {
                    await batchCts.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException)
        {
            // The batch finished or the caller disconnected.
        }
    }

    private static NamedPipeServerStream CreateHardenedServerStream(string pipeName, SecurityIdentifier? allowedCallerSid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }

        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                identity.User,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        // Over-the-Shoulder UAC support (Azure Entra ID / AD standard user elevating with an IT admin account):
        // Grant least-privilege ReadWrite strictly to the kernel-verified parent process's user SID,
        // explicitly refusing broad well-known group SIDs (Everyone, Authenticated Users, Builtin Users).
        if (allowedCallerSid is not null && allowedCallerSid != identity.User)
        {
            if (IsProhibitedBroadSid(allowedCallerSid))
            {
                throw new UnauthorizedAccessException($"Refusing to grant Named Pipe access to broad group SID '{allowedCallerSid.Value}'.");
            }

            security.AddAccessRule(new PipeAccessRule(
                allowedCallerSid,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            inBufferSize: 65536,
            outBufferSize: 65536,
            pipeSecurity: security);
    }

    internal static bool IsProhibitedBroadSid(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.WorldSid)
        || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid)
        || sid.IsWellKnown(WellKnownSidType.AnonymousSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinGuestsSid);

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(256);
        var buffer = new char[1];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return sb.Length > 0 ? sb.ToString() : null;
            }

            var ch = buffer[0];
            if (ch == '\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r')
                {
                    sb.Length--;
                }

                return sb.ToString();
            }

            if (sb.Length >= maxChars)
            {
                throw new InvalidDataException($"IPC payload line exceeded security limit ({maxChars} chars).");
            }

            sb.Append(ch);
        }
    }

    private static bool ConstantTimeStringEquals(string actual, string expected)
    {
        var a = Encoding.UTF8.GetBytes(actual);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
