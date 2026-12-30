using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Diagnostics;

/// <summary>
/// Append-only, thread-safe structured JSON Lines (JSONL) logger scoped to a SessionId
/// with automatic sensitive-data redaction.
/// </summary>
public sealed class JsonlStructuredLogger : IStructuredLogger, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _syncLock = new();
    private readonly StreamWriter _writer;
    private bool _disposed;

    public Guid SessionId { get; }

    public string LogFilePath { get; }

    public JsonlStructuredLogger(string logsDirectory, Guid? sessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);

        SessionId = sessionId ?? Guid.NewGuid();
        Directory.CreateDirectory(logsDirectory);

        var fileName = $"session-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{SessionId:N}.jsonl";
        LogFilePath = Path.Combine(logsDirectory, fileName);

        var stream = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.None);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
    }

    public void Log(StructuredLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var sanitized = entry with
        {
            SessionId = SessionId,
            Message = SecretRedactor.Redact(entry.Message),
            Operation = SecretRedactor.Redact(entry.Operation)
        };

        var jsonLine = JsonSerializer.Serialize(sanitized, SerializerOptions);

        lock (_syncLock)
        {
            _writer.WriteLine(jsonLine);
        }
    }

    public void LogInfo(string operation, string message, string? packageId = null) =>
        Log(new StructuredLogEntry(DateTimeOffset.UtcNow, SessionId, LogSeverity.Information, operation, packageId, null, null, message));

    public void LogWarning(string operation, string message, string? packageId = null) =>
        Log(new StructuredLogEntry(DateTimeOffset.UtcNow, SessionId, LogSeverity.Warning, operation, packageId, null, null, message));

    public void LogSecurity(string operation, string message, ErrorCategory category, string? packageId = null) =>
        Log(new StructuredLogEntry(DateTimeOffset.UtcNow, SessionId, LogSeverity.Security, operation, packageId, null, null, message, ErrorCategory: category));

    public void LogError(string operation, string message, ErrorCategory category, string? packageId = null, int? exitCode = null) =>
        Log(new StructuredLogEntry(DateTimeOffset.UtcNow, SessionId, LogSeverity.Error, operation, packageId, null, null, message, ExitCode: exitCode, ErrorCategory: category));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _writer.Dispose();
            _disposed = true;
        }
    }
}
