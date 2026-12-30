namespace RolloutBay.Domain.Models;

/// <summary>
/// The encrypted part of a set with a password: its apps, its notes, and the apps that no open set uses.
/// Without <see cref="Data"/> the set was opened in memory and must be encrypted again before it is saved.
/// </summary>
public sealed record SetProtection
{
    public static SetProtection Pending { get; } = new();

    public int Iterations { get; init; }

    public string Salt { get; init; } = string.Empty;

    public string Nonce { get; init; } = string.Empty;

    public string Tag { get; init; } = string.Empty;

    public string Data { get; init; } = string.Empty;
}
