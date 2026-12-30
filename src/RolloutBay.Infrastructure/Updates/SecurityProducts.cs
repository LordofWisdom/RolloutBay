using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>
/// Which WinGet app is which product of the vulnerability database. Every pair in <c>security-products.json</c> was compared with the
/// feed by hand: a wrong pair would make a false statement about security. An app that is not listed is "unknown", never "safe".
/// </summary>
public sealed class SecurityProducts
{
    private readonly Dictionary<string, IReadOnlyList<string>> _byId;

    public SecurityProducts(IReadOnlyDictionary<string, IReadOnlyList<string>> byId)
    {
        ArgumentNullException.ThrowIfNull(byId);
        _byId = new Dictionary<string, IReadOnlyList<string>>(byId, StringComparer.OrdinalIgnoreCase);
        Names = _byId.Values.SelectMany(p => p).ToHashSet(StringComparer.Ordinal);
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Names.Order(StringComparer.Ordinal)))))[..16];
    }

    public static SecurityProducts BuiltIn { get; } = Load();

    public IReadOnlySet<string> Names { get; }

    /// <summary>Changes with the list, because a saved copy only contains the products that were watched at that time.</summary>
    public string Fingerprint { get; }

    public IReadOnlyCollection<string> PackageIds => _byId.Keys;

    /// <summary>"Python.Python.3.*" covers every version; the longest matching entry counts.</summary>
    public IReadOnlyList<string> Find(string packageId)
    {
        ArgumentNullException.ThrowIfNull(packageId);
        if (_byId.TryGetValue(packageId, out var exact)) return exact;
        for (var end = packageId.LastIndexOf('.'); end > 0; end = packageId.LastIndexOf('.', end - 1))
        {
            if (_byId.TryGetValue(packageId[..end] + ".*", out var family)) return family;
        }

        return [];
    }

    private static SecurityProducts Load()
    {
        using var stream = typeof(SecurityProducts).Assembly.GetManifestResourceStream("RolloutBay.security-products.json")!;
        return new SecurityProducts(JsonSerializer.Deserialize<Dictionary<string, IReadOnlyList<string>>>(stream)!);
    }
}
