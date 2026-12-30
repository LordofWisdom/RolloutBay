using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RolloutBay.Application.Configuration;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Application.Setup;

/// <summary>The key of one password. It stays in memory while the set is open, so that saving does not ask again.</summary>
public sealed class SetKey : IDisposable
{
    private readonly byte[] _key;
    private bool _disposed;

    internal SetKey(byte[] key, byte[] salt, int iterations) => (_key, Salt, Iterations) = (key, salt, iterations);

    /// <summary>After disposal it is all zeros: a set encrypted with it would be lost, and readable for everybody.</summary>
    internal byte[] Key
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _key;
        }
    }

    internal byte[] Salt { get; }
    internal int Iterations { get; }

    /// <summary>For a copy of the set, which gets the same password.</summary>
    public SetKey Copy() => new([.. Key], [.. Salt], Iterations);

    public bool Matches(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > SetPassword.MaxLength) return false;
        using var other = SetPassword.Derive(password, Salt, Iterations);
        return CryptographicOperations.FixedTimeEquals(Key, other.Key);
    }

    public void Dispose()
    {
        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
    }
}

public sealed record OpenedSet(DepartmentProfile Set, IReadOnlyList<PackageDefinition> Packages, SetKey Key);

/// <summary>
/// Sets with a password. The apps are encrypted (PBKDF2-SHA256, AES-256-GCM), so editing the file does not open the set.
/// Name, group, picture and description stay readable, because the home page shows them. Whoever may write to the folder
/// can still delete or replace a set; only the administrator lock detects that.
/// </summary>
public static class SetPassword
{
    public const int MinIterations = 100_000;
    public const int MaxLength = 256;
    private const int DefaultIterations = 600_000;
    private const int MaxIterations = 5_000_000; // An edited file must not block the computer for minutes.
    private const int MaxDataLength = 12 * 1024 * 1024;
    private const int KeySize = 32;
    private const int SaltSize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 32, RespectNullableAnnotations = true, Converters = { new JsonStringEnumConverter() } };

    public static SetKey CreateKey(string password, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(password.Length, MaxLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, MinIterations);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaxIterations);
        return Derive(password, RandomNumberGenerator.GetBytes(SaltSize), iterations);
    }

    /// <param name="packages">Every app that is encrypted together with the set.</param>
    public static DepartmentProfile Seal(DepartmentProfile set, IReadOnlyList<PackageDefinition> packages, SetKey key)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(key);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Content(set.PackageIds, set.OptionalPackageIds, set.WorkflowNotes, packages), Json);
        try
        {
            // TryOpen refuses more, so the set could never be opened again.
            if ((plain.Length + 2L) / 3 * 4 > MaxDataLength) throw new InvalidOperationException($"The set '{set.Id}' is too large for a password.");
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var (data, tag) = (new byte[plain.Length], new byte[TagSize]);
            using var aes = new AesGcm(key.Key, TagSize);
            aes.Encrypt(nonce, plain, data, tag, BoundTo(set, key.Iterations));
            return (set with
            {
                Protection = new SetProtection
                {
                    Iterations = key.Iterations,
                    Salt = Convert.ToBase64String(key.Salt),
                    Nonce = Convert.ToBase64String(nonce),
                    Tag = Convert.ToBase64String(tag),
                    Data = Convert.ToBase64String(data)
                }
            }).AsStored();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Null when the password is wrong or the content was changed; the two cannot be told apart.</summary>
    public static OpenedSet? TryOpen(DepartmentProfile set, string password)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (string.IsNullOrEmpty(password) || password.Length > MaxLength
            || set.Protection is not { Iterations: >= MinIterations and <= MaxIterations } stored
            || Bytes(stored.Salt, SaltSize) is not { } salt
            || Bytes(stored.Nonce, NonceSize) is not { } nonce
            || Bytes(stored.Tag, TagSize) is not { } tag
            || Bytes(stored.Data, length: null) is not { Length: > 0 } data)
        {
            return null;
        }

        var key = Derive(password, salt, stored.Iterations);
        var plain = new byte[data.Length];
        try
        {
            using var aes = new AesGcm(key.Key, TagSize);
            aes.Decrypt(nonce, data, tag, plain, BoundTo(set, stored.Iterations));
            if (JsonSerializer.Deserialize<Content>(plain, Json) is { PackageIds: not null, OptionalPackageIds: not null, Packages: not null } content)
            {
                return new OpenedSet(
                    set with
                    {
                        PackageIds = content.PackageIds,
                        OptionalPackageIds = content.OptionalPackageIds,
                        WorkflowNotes = content.WorkflowNotes ?? string.Empty,
                        Protection = SetProtection.Pending
                    },
                    content.Packages.Where(IsSafe).ToList(),
                    key);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            // Wrong password, or a changed file.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        key.Dispose();
        return null;
    }

    /// <summary>
    /// The form for every file: open sets with a password are encrypted again, closed ones stay as they are, and apps that
    /// only sets with a password use are left out of the readable catalog. A set takes all its apps along, also those that
    /// are readable today: nobody can see later that a locked set still needs them.
    /// </summary>
    /// <param name="keys">The keys of the sets that are open, by set ID.</param>
    public static (SoftwareCatalog Catalog, DepartmentProfileCatalog Sets) ForStorage(
        SoftwareCatalog catalog, DepartmentProfileCatalog sets, IReadOnlyDictionary<string, SetKey> keys)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sets);
        ArgumentNullException.ThrowIfNull(keys);
        if (!sets.Profiles.Any(s => s.HasPassword)) return (catalog, sets);

        var ownKeys = new Dictionary<string, SetKey>(keys, StringComparer.OrdinalIgnoreCase);
        var byId = catalog.Packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var openSets = sets.Profiles.Where(s => s is { HasPassword: true, IsSealed: false }).ToList();
        var inOpenSets = WithPrerequisites(openSets.SelectMany(AppsOf), byId);
        // An app that TryOpen would refuse must stay readable; otherwise it would be lost.
        var readable = WithPrerequisites(
            sets.Profiles.Where(s => !s.HasPassword).SelectMany(AppsOf)
                .Concat(catalog.Packages.Where(p => !inOpenSets.Contains(p.Id) || !IsSafe(p)).Select(p => p.Id)), byId);

        var stored = sets.Profiles.Select(set =>
        {
            if (!set.HasPassword || set.IsSealed) return set.AsStored();
            if (!ownKeys.TryGetValue(set.Id, out var key)) throw new InvalidOperationException($"The set '{set.Id}' has a password but no key, so it cannot be saved.");
            var own = WithPrerequisites(AppsOf(set), byId);
            return Seal(set, catalog.Packages.Where(p => own.Contains(p.Id) && IsSafe(p)).ToList(), key);
        }).ToList();

        return (
            new SoftwareCatalog { SchemaVersion = catalog.SchemaVersion, Packages = catalog.Packages.Where(p => readable.Contains(p.Id)).ToList() },
            new DepartmentProfileCatalog { SchemaVersion = sets.SchemaVersion, Profiles = stored });
    }

    /// <summary>Closes one open set: its encrypted form, and the apps that must disappear from the screen with it.</summary>
    public static (DepartmentProfile Sealed, IReadOnlySet<string> AppsToRemove) Close(
        string setId, SoftwareCatalog catalog, DepartmentProfileCatalog sets, IReadOnlyDictionary<string, SetKey> keys)
    {
        var (readable, stored) = ForStorage(catalog, sets, keys);
        var byId = catalog.Packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var apps = WithPrerequisites(sets.Profiles.Where(s => IsNamed(s, setId)).SelectMany(AppsOf), byId);
        apps.ExceptWith(readable.Packages.Select(p => p.Id));
        apps.ExceptWith(WithPrerequisites(sets.Profiles.Where(s => !IsNamed(s, setId)).SelectMany(AppsOf), byId));
        return (stored.Profiles.Single(s => IsNamed(s, setId)), apps);
    }

    /// <summary>
    /// Apps in the catalog that are not the ones the set was saved with. The catalog may be newer, but the app may also have
    /// come with an import, which cannot see locked sets. Only a person can tell.
    /// </summary>
    public static IReadOnlyList<BundlePackageDifference> Differences(SoftwareCatalog catalog, OpenedSet opened)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(opened);
        var byId = catalog.Packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        return opened.Packages
            .Where(p => byId.ContainsKey(p.Id))
            .Select(p => new BundlePackageDifference(p.Id, p.DisplayName, ConfigurationBundleService.FindDifferences(byId[p.Id], p)))
            .Where(d => d.Fields.Count > 0)
            .ToList();
    }

    /// <summary>The catalog together with the apps of an opened set; null when they do not fit together and could not be saved.</summary>
    /// <param name="useSetVersions">Which one counts for the apps in <see cref="Differences"/>.</param>
    public static SoftwareCatalog? Join(SoftwareCatalog catalog, OpenedSet opened, bool useSetVersions)
    {
        var different = Differences(catalog, opened).Select(d => d.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ofSet = opened.Packages.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var packages = catalog.Packages.Select(p => useSetVersions && different.Contains(p.Id) ? ofSet[p.Id] : p).ToList();
        var known = packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        packages.AddRange(ofSet.Values.Where(p => !known.Contains(p.Id)));
        try
        {
            _ = DependencyResolver.ResolveExecutionOrder(packages, packages.Select(p => p.Id));
            return new SoftwareCatalog { SchemaVersion = catalog.SchemaVersion, Packages = packages };
        }
        catch (Exception ex) when (ex is MissingDependencyException or CircularDependencyException)
        {
            return null;
        }
    }

    /// <summary>One mark per password, the same after every save. An unknown mark in the file means that somebody else set a password.</summary>
    public static IReadOnlySet<string> MarksOf(DepartmentProfileCatalog sets)
    {
        ArgumentNullException.ThrowIfNull(sets);
        return sets.Profiles.Where(s => s.IsSealed).Select(s => s.Protection!.Salt).ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsNamed(DepartmentProfile set, string id) => string.Equals(set.Id, id, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> AppsOf(DepartmentProfile set) => set.PackageIds.Concat(set.OptionalPackageIds);

    private static HashSet<string> WithPrerequisites(IEnumerable<string> ids, Dictionary<string, PackageDefinition> byId)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var open = new Queue<string>(ids);
        while (open.TryDequeue(out var id))
        {
            if (!all.Add(id) || !byId.TryGetValue(id, out var package)) continue;
            foreach (var needed in package.Prerequisites) open.Enqueue(needed);
        }

        return all;
    }

    private static bool IsSafe(PackageDefinition? package) => package is not null && ConfigurationBundleService.FindProblem(package) is null;

    /// <summary>Content that was copied into another set does not open there.</summary>
    private static byte[] BoundTo(DepartmentProfile set, int iterations) =>
        Encoding.UTF8.GetBytes($"rolloutbay-set-v1|{set.Id.ToUpperInvariant()}|{iterations}");

    internal static SetKey Derive(string password, byte[] salt, int iterations)
    {
        var secret = Encoding.UTF8.GetBytes(password);
        try
        {
            return new SetKey(Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, KeySize), salt, iterations);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static byte[]? Bytes(string? base64, int? length)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > MaxDataLength) return null;
        var bytes = new byte[base64.Length];
        return Convert.TryFromBase64String(base64, bytes, out var written) && (length is null || written == length) ? bytes[..written] : null;
    }

    private sealed record Content(
        IReadOnlyList<string> PackageIds, IReadOnlyList<string> OptionalPackageIds, string? WorkflowNotes, IReadOnlyList<PackageDefinition> Packages);
}

/// <summary>
/// Slows down guessing in the window. It forgets everything when the program ends: the protection against somebody who
/// copied the file is the slow key derivation and a good password.
/// </summary>
public sealed class SetPasswordGate(Func<DateTimeOffset>? clock = null)
{
    private const int FreeTries = 4;
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(15);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, (int Count, DateTimeOffset Last)> _failures = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan WaitFor(string setId)
    {
        if (!_failures.TryGetValue(setId, out var failure) || failure.Count <= FreeTries) return TimeSpan.Zero;
        var seconds = 30 * Math.Pow(2, Math.Min(failure.Count - FreeTries - 1, 10));
        var left = failure.Last + TimeSpan.FromSeconds(Math.Min(seconds, Longest.TotalSeconds)) - _clock();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    public void Failed(string setId) => _failures[setId] = (_failures.GetValueOrDefault(setId).Count + 1, _clock());

    public void Succeeded(string setId) => _failures.Remove(setId);
}
