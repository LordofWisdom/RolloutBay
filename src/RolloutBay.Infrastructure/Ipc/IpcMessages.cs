using System.Text.Json;
using System.Text.Json.Serialization;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Ipc;

public enum WorkerBatchOperation
{
    Install = 0,
    Uninstall = 1,
    Update = 2,
    ConfigureUpdates = 3
}

public sealed record IpcHandshakeRequest(Guid SessionId, string Nonce);

public sealed record IpcHandshakeResponse(bool Accepted, string Message);

public sealed record IpcExecuteBatchRequest(
    Guid SessionId,
    InstallMode Mode,
    IReadOnlyList<PackageDefinition> OrderedPackages,
    IReadOnlyDictionary<string, string> PackageSourcePaths,
    WorkerBatchOperation Operation = WorkerBatchOperation.Install,
    UpdateInstruction? UpdateInstruction = null,
    IReadOnlyDictionary<string, string>? UninstallTargets = null);

/// <summary>Messages the desktop process may send while a batch is running.</summary>
public static class IpcControlMessage
{
    public const string Cancel = "CANCEL";
}

public sealed record IpcStreamEvent(
    string EventType,
    InstallOutcome? Outcome = null,
    string? Message = null,
    string? PackageId = null)
{
    public const string OutcomeEvent = "Outcome";

    /// <summary>The worker began with the package named in <see cref="PackageId"/>. Shown to the user, never used for a decision.</summary>
    public const string StartedEvent = "Started";
    public const string CompletedEvent = "Completed";
    public const string ErrorEvent = "Error";
}

internal static class IpcJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
