using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Environment;

public enum PortableDataProblem
{
    None,
    NotRolloutBay,
    OverlapsNewFolder
}

public sealed record PortableDataImportResult(
    int CopiedFiles,
    int KeptExisting,
    int SkippedLinks,
    IReadOnlyList<string> MissingFolders);

/// <summary>
/// Copies the data of a portable copy to a newly installed one. The old folder is only read, and existing files are kept.
/// Everything is prepared in a staging folder; once complete, that folder is renamed and its files are moved into place.
/// A move that was interrupted is completed later, so a half-finished copy never counts as finished.
/// </summary>
public static class PortableDataImport
{
    private const string StagingFolderName = ".import";
    private const string ReadyFolderName = ".import-ready";
    private const string KioskFileName = "rolloutbay.kiosk.signed.json";
    private const string PathMapName = "imported-paths.dpapi";
    private const string PlainPathMapName = "imported-paths.json";
    private static readonly byte[] PathMapEntropy = Encoding.UTF8.GetBytes("RolloutBay.ImportedPaths.DPAPI.v1");
    private const long SpareBytes = 100 * 1024 * 1024;

    private static readonly string[] StandardFolders = ["installers", "logs", "reports", "catalog", "config"];

    private static readonly string[] PathKeys =
    [
        "path", "catalogFilePath", "profilesFilePath", "localOverrideCatalogPath",
        "localCacheDirectory", "logsDirectory", "reportsDirectory", "customSourceDirectory"
    ];

    // The policy comes first: without its vault the application reports tampering instead of starting unlocked.
    // The settings come last.
    private static readonly string[] FirstFiles = [Path.Combine("config", "security.policy.json")];
    private static readonly string[] LastFiles = [Path.Combine("config", "settings.json")];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Which folders were copied. Kept with the new data, because sealed Admin Lock files still name the old ones.</summary>
    private sealed record PathMap(string Source, string[] Copied, string[] Skipped)
    {
        public bool WasCopied(string path) =>
            Copied.Any(name => IsSameOrInside(path, Path.Combine(Source, name)))
            && !Skipped.Any(link => IsSameOrInside(path, link));
    }

    public static PortableDataProblem Check(string sourceFolder, AppFolders folders)
    {
        var source = Normalize(sourceFolder);
        if (!File.Exists(Path.Combine(source, "catalog", "packages.sample.json"))
            && !File.Exists(Path.Combine(source, "config", "settings.json"))
            && !File.Exists(Path.Combine(source, "config", "security.policy.json")))
        {
            return PortableDataProblem.NotRolloutBay;
        }

        return IsSameOrInside(source, folders.DataRoot) || IsSameOrInside(folders.DataRoot, source)
            ? PortableDataProblem.OverlapsNewFolder
            : PortableDataProblem.None;
    }

    /// <summary>Keeps a second window from importing at the same time; null when the lock cannot be taken.</summary>
    public static IDisposable? TryLock(AppFolders folders)
    {
        Directory.CreateDirectory(folders.DataRoot);
        try
        {
            return new FileStream(
                Path.Combine(folders.DataRoot, ".import.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool HasUnfinishedCopy(AppFolders folders) => Directory.Exists(Path.Combine(folders.DataRoot, ReadyFolderName));

    public static bool HasStaging(AppFolders folders) => Directory.Exists(Path.Combine(folders.DataRoot, StagingFolderName));

    /// <summary>Removes what an interrupted preparation left behind; it can hold gigabytes of installers.</summary>
    public static void DiscardStaging(AppFolders folders)
    {
        var staging = Path.Combine(folders.DataRoot, StagingFolderName);
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    public static Task<PortableDataImportResult> CopyAsync(
        string sourceFolder,
        AppFolders folders,
        Func<string, long>? freeSpace = null)
    {
        ArgumentNullException.ThrowIfNull(folders);
        return Task.Run(() => Copy(Normalize(sourceFolder), folders, freeSpace ?? GetFreeSpace));
    }

    /// <summary>Completes a copy whose files were already prepared.</summary>
    public static Task FinishAsync(AppFolders folders) => Task.Run(() => Publish(folders));

    /// <summary>Replaces the old folder in sealed settings with the new one; without an earlier import nothing changes.</summary>
    public static string MapPaths(string json, AppFolders folders) =>
        ReadPathMap(folders) is { } map ? MapPaths(json, map, folders.DataRoot, missing: null) : json;

    public static SoftwareCatalog MapPaths(SoftwareCatalog catalog, AppFolders folders) =>
        ReadPathMap(folders) is { } map
            ? JsonSerializer.Deserialize<SoftwareCatalog>(
                MapPaths(JsonSerializer.Serialize(catalog, JsonOptions), map, folders.DataRoot, missing: null),
                JsonOptions) ?? catalog
            : catalog;

    /// <summary>
    /// Earlier versions wrote the map as plain text, which is no longer trusted. True when these sealed paths still need it,
    /// so that the administrator can be told; the content of the file is used for nothing else.
    /// </summary>
    public static bool NeedsUntrustedPathMap(string settingsJson, SoftwareCatalog catalog, AppFolders folders)
    {
        try
        {
            var file = Path.Combine(folders.DataRoot, "config", PlainPathMapName);
            return folders.IsInstalled && File.Exists(file)
                && ParsePathMap(File.ReadAllBytes(file)) is { } map
                && new[] { settingsJson, JsonSerializer.Serialize(catalog, JsonOptions) }
                    .Any(json => MapPaths(json, map, folders.DataRoot, missing: null) != json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Call once the sealed files were saved again: they now name the new folder, and later changes must stay. The plain map
    /// of an earlier version stays while the saved files still name the old folder, because the warning depends on it.
    /// </summary>
    public static void ForgetPathMap(AppFolders folders, string settingsJson, SoftwareCatalog catalog)
    {
        if (!NeedsUntrustedPathMap(settingsJson, catalog, folders))
        {
            ForgetPathMap(folders);
            return;
        }

        File.Delete(Path.Combine(folders.DataRoot, "config", PathMapName));
    }

    public static void ForgetPathMap(AppFolders folders)
    {
        foreach (var name in new[] { PathMapName, PlainPathMapName })
        {
            var file = Path.Combine(folders.DataRoot, "config", name);
            if (folders.IsInstalled && File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private static PortableDataImportResult Copy(string source, AppFolders folders, Func<string, long> freeSpace)
    {
        if (!folders.CanImport || HasUnfinishedCopy(folders) || Check(source, folders) != PortableDataProblem.None)
        {
            throw new InvalidOperationException("The data of this folder cannot be copied to the installed copy.");
        }

        DiscardStaging(folders);
        ForgetPathMap(folders);

        string[] copied = [.. StandardFolders, .. FindOtherDataPaths(source)];
        var files = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();
        foreach (var name in copied)
        {
            var path = Path.Combine(source, name);
            if (File.Exists(path))
            {
                Collect(new FileInfo(path), files, skipped);
            }
            else if (Directory.Exists(path))
            {
                Collect(new DirectoryInfo(path), files, skipped);
            }
        }

        // The built-in catalog and the schemas belong to the program, not to the user.
        var catalog = Path.Combine(source, "catalog");
        foreach (var path in files.Keys.Where(path => IsSameOrInside(path, Path.Combine(catalog, "schemas"))
            || IsSameOrInside(path, Path.Combine(catalog, "online-office-catalog.json"))).ToList())
        {
            files.Remove(path);
        }

        if (files.Values.Sum(file => file.Length) + SpareBytes > freeSpace(folders.DataRoot))
        {
            throw new IOException("There is not enough free disk space to copy the data.");
        }

        var staging = Path.Combine(folders.DataRoot, StagingFolderName);
        var map = new PathMap(source, copied, [.. skipped]);
        var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in files.Keys)
            {
                var target = Path.Combine(staging, Path.GetRelativePath(source, path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(path, target);
                // A read-only file could not be edited or cleaned up in the new folder.
                File.SetAttributes(target, FileAttributes.Normal);
                if (HoldsPaths(path, source))
                {
                    File.WriteAllText(target, MapPaths(File.ReadAllText(target), map, folders.DataRoot, missing));
                }
            }

            if (files.ContainsKey(Path.Combine(source, "config", KioskFileName)) || files.ContainsKey(Path.Combine(source, "config", "rolloutbay.vault.enc")))
            {
                File.WriteAllBytes(
                    Path.Combine(staging, "config", PathMapName),
                    DpapiHelper.ProtectCurrentUser(JsonSerializer.SerializeToUtf8Bytes(map, JsonOptions), PathMapEntropy));
            }

            MarkReady(staging, Path.Combine(folders.DataRoot, ReadyFolderName));
        }
        catch
        {
            try
            {
                DiscardStaging(folders);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The leftover is never used and is removed on the next start; the first error matters more.
            }

            throw;
        }

        var kept = Publish(folders);
        return new PortableDataImportResult(files.Count - kept, kept, skipped.Count, [.. missing]);
    }

    /// <summary>A virus scanner may still read a new file, and Windows then refuses to rename the folder.</summary>
    private static void MarkReady(string staging, string ready)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(staging, ready);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(500);
            }
        }
    }

    /// <summary>Moves the prepared files into place and returns how many existing files were kept instead.</summary>
    private static int Publish(AppFolders folders)
    {
        var ready = Path.Combine(folders.DataRoot, ReadyFolderName);
        var kept = 0;
        foreach (var relative in Directory.GetFiles(ready, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(ready, file))
            .OrderBy(file => FirstFiles.Contains(file, StringComparer.OrdinalIgnoreCase) ? 0
                : LastFiles.Contains(file, StringComparer.OrdinalIgnoreCase) ? 2 : 1))
        {
            var target = Path.Combine(folders.DataRoot, relative);
            if (File.Exists(target))
            {
                kept++;
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(Path.Combine(ready, relative), target);
        }

        Directory.Delete(ready, recursive: true);
        return kept;
    }

    /// <summary>Folders and files that the settings use inside the old folder, in addition to the standard ones.</summary>
    private static List<string> FindOtherDataPaths(string source)
    {
        var found = new List<string>();
        var catalog = new DirectoryInfo(Path.Combine(source, "catalog"));
        var files = catalog.Exists ? catalog.GetFiles("*.json").Select(file => file.FullName) : [];
        var texts = files.Append(Path.Combine(source, "config", "settings.json")).Where(File.Exists).Select(File.ReadAllText);
        foreach (var text in texts.Concat(ReadKioskTexts(Path.Combine(source, "config", KioskFileName))))
        {
            VisitPaths(text, value =>
            {
                var full = Path.GetFullPath(Path.Combine(source, value));
                if (IsSameOrInside(full, source) && full.Length > source.Length + 1 && Path.Exists(full))
                {
                    var relative = Path.GetRelativePath(source, full);
                    if (!StandardFolders.Any(name => IsSameOrInside(relative, name)))
                    {
                        found.Add(relative);
                    }
                }

                return value;
            });
        }

        return found;
    }

    /// <summary>
    /// The settings and packages of a locked copy are only in the signed kiosk file and the encrypted vault. The kiosk file is
    /// readable; its signature does not matter here, because it only decides which folders of the old copy are copied.
    /// </summary>
    private static List<string> ReadKioskTexts(string file)
    {
        try
        {
            if (File.Exists(file)
                && Parse(File.ReadAllText(file))?["payloadBase64"]?.GetValue<string>() is { } encoded
                && Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded))) is { } payload)
            {
                return payload["runtimeSettingsJson"]?.GetValue<string>() is { } settings
                    ? [payload.ToJsonString(), settings]
                    : [payload.ToJsonString()];
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            // The application reports a damaged kiosk file itself when it starts with the copied data.
        }

        return [];

        static JsonNode? Parse(string json) => JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true });
    }

    private static void Collect(FileSystemInfo entry, Dictionary<string, FileInfo> files, List<string> skipped)
    {
        // LinkTarget is only set for symbolic links and junctions; files of a cloud drive are ordinary data.
        if (entry.LinkTarget is not null)
        {
            skipped.Add(entry.FullName);
        }
        else if (entry is FileInfo file)
        {
            files[file.FullName] = file;
        }
        else if (entry is DirectoryInfo folder)
        {
            foreach (var child in folder.EnumerateFileSystemInfos())
            {
                Collect(child, files, skipped);
            }
        }
    }

    // The Admin Lock files are signed and must stay as they are.
    private static bool HoldsPaths(string path, string source) =>
        IsSameOrInside(path, Path.Combine(source, "config", "settings.json"))
        || (IsSameOrInside(path, Path.Combine(source, "catalog")) && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

    private static PathMap? ReadPathMap(AppFolders folders)
    {
        var file = Path.Combine(folders.DataRoot, "config", PathMapName);
        try
        {
            return folders.IsInstalled && File.Exists(file)
                ? ParsePathMap(DpapiHelper.UnprotectCurrentUser(File.ReadAllBytes(file), PathMapEntropy))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    private static PathMap? ParsePathMap(byte[] json) =>
        JsonSerializer.Deserialize<PathMap>(json, JsonOptions) is { Source: not null, Copied: not null, Skipped: not null } map
        && map.Copied.All(IsPlainRelativePath)
            ? map
            : null;

    // The map redirects paths of the signed Admin Lock files, so it is sealed for this Windows account: a file written by hand
    // or by another account is ignored. A program of the same user could still seal one, so it may only name folders inside
    // the old copy.
    private static bool IsPlainRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !path.Split('\\', '/').Contains("..");

    /// <summary>Without a list for missing folders the text comes from sealed files, whose relative paths are never changed.</summary>
    private static string MapPaths(string json, PathMap map, string dataRoot, SortedSet<string>? missing) =>
        VisitPaths(json, value =>
        {
            var full = Path.GetFullPath(Path.Combine(map.Source, value));
            if (!Path.IsPathFullyQualified(value))
            {
                // A copied relative path stays valid; any other one would point to an empty place in the new folder.
                return missing is null || map.WasCopied(full) || !Path.Exists(full) ? value : full;
            }

            if (map.WasCopied(full))
            {
                return dataRoot + full[map.Source.TrimEnd('\\').Length..];
            }

            // Network shares are not checked; an unreachable one would block for a long time.
            if (missing is not null && !value.StartsWith(@"\\", StringComparison.Ordinal) && !Path.Exists(full))
            {
                missing.Add(value);
            }

            return value;
        });

    /// <summary>Applies the change to every path setting; returns the same text when nothing changed or it is not valid.</summary>
    private static string VisitPaths(string json, Func<string, string> change)
    {
        try
        {
            var root = JsonNode.Parse(json);
            return root is not null && Visit(root, change) ? root.ToJsonString(JsonOptions) : json;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // The application already sets damaged files aside when it reads them.
            return json;
        }
    }

    private static bool Visit(JsonNode node, Func<string, string> change)
    {
        var changed = false;
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj.ToList())
            {
                if (value is JsonValue)
                {
                    if (value.GetValueKind() == JsonValueKind.String
                        && PathKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
                        && value.GetValue<string>() is { } text
                        && !string.IsNullOrWhiteSpace(text)
                        && change(text) is var updated
                        && updated != text)
                    {
                        obj[key] = updated;
                        changed = true;
                    }
                }
                else if (value is not null)
                {
                    changed |= Visit(value, change);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array.OfType<JsonNode>())
            {
                changed |= Visit(item, change);
            }
        }

        return changed;
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        var prefix = folder.TrimEnd('\\');
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (path.Length == prefix.Length || path[prefix.Length] is '\\' or '/');
    }

    private static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private static long GetFreeSpace(string folder)
    {
        var root = Path.GetPathRoot(folder)!;
        // The free space of a redirected profile on a network share is unknown; the copy itself then reports a full disk.
        return root.StartsWith(@"\\", StringComparison.Ordinal) ? long.MaxValue : new DriveInfo(root).AvailableFreeSpace;
    }
}
