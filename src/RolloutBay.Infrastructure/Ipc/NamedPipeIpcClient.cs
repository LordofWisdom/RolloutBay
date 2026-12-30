using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Ipc;

/// <summary>
/// Named Pipe client used by the unelevated desktop process to authenticate with
/// the elevated RolloutBay.Worker and stream live package installation outcomes.
/// </summary>
public sealed class NamedPipeIpcClient
{
    private readonly TimeSpan _defaultConnectTimeout;
    private readonly TimeSpan _cancelGracePeriod;

    public NamedPipeIpcClient(TimeSpan? defaultConnectTimeout = null, TimeSpan? cancelGracePeriod = null)
    {
        _cancelGracePeriod = cancelGracePeriod ?? TimeSpan.FromSeconds(20);
        _defaultConnectTimeout = defaultConnectTimeout ?? TimeSpan.FromSeconds(30);
    }

    public async Task<IReadOnlyList<InstallOutcome>> ExecuteBatchAsync(
        string pipeName,
        Guid sessionId,
        string nonce,
        IpcExecuteBatchRequest batchRequest,
        IProgress<InstallOutcome>? progress = null,
        IProgress<InstallActivity>? activity = null,
        TimeSpan? connectTimeout = null,
        int? expectedServerPid = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);
        ArgumentNullException.ThrowIfNull(batchRequest);

        await using var clientStream = new NamedPipeClientStream(
            serverName: ".",
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous,
            // The other side may learn who calls, but must not act in the name of this user.
            impersonationLevel: TokenImpersonationLevel.Identification);

        var timeoutMs = (int)(connectTimeout ?? _defaultConnectTimeout).TotalMilliseconds;
        await clientStream.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);

        // Another program of the same user could open the pipe first and report invented results.
        if (expectedServerPid is { } expected && OperatingSystem.IsWindows()
            && (!GetNamedPipeServerProcessId(clientStream.SafePipeHandle, out var actual) || actual != (uint)expected))
        {
            throw new UnauthorizedAccessException("Named pipe server verification failed: another process answered instead of the worker.");
        }

        using var reader = new StreamReader(clientStream, new UTF8Encoding(false), leaveOpen: true);
        await using var writer = new StreamWriter(clientStream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true
        };

        var handshake = new IpcHandshakeRequest(sessionId, nonce);
        await writer.WriteLineAsync(JsonSerializer.Serialize(handshake, IpcJson.Options)).ConfigureAwait(false);

        var handshakeReplyLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        var handshakeReply = string.IsNullOrWhiteSpace(handshakeReplyLine)
            ? null
            : JsonSerializer.Deserialize<IpcHandshakeResponse>(handshakeReplyLine, IpcJson.Options);

        if (handshakeReply is null || !handshakeReply.Accepted)
        {
            throw new UnauthorizedAccessException(handshakeReply?.Message ?? "IPC handshake rejected.");
        }

        await writer.WriteLineAsync(JsonSerializer.Serialize(batchRequest, IpcJson.Options)).ConfigureAwait(false);

        // After a cancel request the worker still reports what happened to the running package,
        // so reading continues for a short grace period instead of closing the pipe at once.
        var outcomes = new List<InstallOutcome>();
        var completed = false;
        using var readCts = new CancellationTokenSource();
        var cancelRequest = Task.CompletedTask;
        await using var cancelRegistration = cancellationToken.Register(() =>
        {
            cancelRequest = RequestCancelAsync(writer);
            readCts.CancelAfter(_cancelGracePeriod);
        }).ConfigureAwait(false);

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (line is null)
            {
                break;
            }

            var ev = JsonSerializer.Deserialize<IpcStreamEvent>(line, IpcJson.Options);
            if (ev is null)
            {
                continue;
            }

            if (string.Equals(ev.EventType, IpcStreamEvent.OutcomeEvent, StringComparison.Ordinal) && ev.Outcome is not null)
            {
                outcomes.Add(ev.Outcome);
                progress?.Report(ev.Outcome);
            }
            else if (string.Equals(ev.EventType, IpcStreamEvent.StartedEvent, StringComparison.Ordinal) && ev.PackageId is not null)
            {
                activity?.Report(new InstallActivity(InstallActivityKind.Installing, ev.PackageId));
            }
            else if (string.Equals(ev.EventType, IpcStreamEvent.CompletedEvent, StringComparison.Ordinal))
            {
                completed = true;
                break;
            }
            else if (string.Equals(ev.EventType, IpcStreamEvent.ErrorEvent, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Elevated worker reported error: {ev.Message}");
            }
        }

        await cancelRequest.ConfigureAwait(false);
        if (!completed && cancellationToken.IsCancellationRequested && outcomes.Count < batchRequest.OrderedPackages.Count)
        {
            // Results received so far were already reported through progress.
            throw new IOException("The elevated worker did not confirm the cancellation.");
        }

        return outcomes;
    }

    private static async Task RequestCancelAsync(StreamWriter writer)
    {
        try
        {
            await writer.WriteLineAsync(IpcControlMessage.Cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The worker already finished.
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
