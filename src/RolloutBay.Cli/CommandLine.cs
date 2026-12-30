using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using RolloutBay.Application.Catalog;
using RolloutBay.Application.Configuration;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Cli;

/// <summary>
/// Read-only access to the catalog and the department sets for scripts, CI and AI agents.
/// It never installs, downloads or writes: installing needs a person who sees the administrator prompt.
/// </summary>
public static class CommandLine
{
    private const int Success = 0;
    private const int Problem = 1;
    private const int WrongUsage = 2;
    private const string LockedSchemaVersion = "1.0-vault-locked";

    private const string Usage = """
        RolloutBay command line (read-only: it never installs, downloads or changes anything)

          rolloutbay.cli validate            check the catalog and the department sets
          rolloutbay.cli sets                list the department sets
          rolloutbay.cli plan <set-id>       show what a set would install, in order
          rolloutbay.cli search <text>       search the built-in WinGet catalog

        Options
          --json             machine-readable output
          --folder <path>    folder of a RolloutBay copy (default: the folder of this program)

        Exit codes: 0 = success, 1 = a problem was found, 2 = wrong usage
        """;

    private static readonly JsonSerializerOptions JsonOutput = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions JsonInput = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        AppFolders? defaultFolders = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args is ["--help"] or ["-h"] or ["help"])
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return Success;
        }

        if (Request.Parse(args) is not { } request)
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);
            return WrongUsage;
        }

        try
        {
            var folders = request.Folder is null
                ? defaultFolders ?? AppFolders.Locate()
                : new AppFolders(Path.GetFullPath(request.Folder), Path.GetFullPath(request.Folder), IsInstalled: false);

            if (request.Command == "search")
            {
                return await SearchAsync(folders, request, output).ConfigureAwait(false);
            }

            var loaded = await LoadAsync(folders, cancellationToken).ConfigureAwait(false);
            return request.Command switch
            {
                "validate" => await ValidateAsync(folders, loaded, request, output).ConfigureAwait(false),
                "sets" => await SetsAsync(loaded, request, output).ConfigureAwait(false),
                _ => await PlanAsync(loaded, request, output, error).ConfigureAwait(false)
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException or UnauthorizedAccessException
            or ArgumentException or KeyNotFoundException or NullReferenceException or MissingDependencyException or CircularDependencyException)
        {
            if (request.Json)
            {
                await WriteJsonAsync(output, new { valid = false, error = ex.Message }).ConfigureAwait(false);
            }
            else
            {
                await error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            }

            return Problem;
        }
    }

    private static async Task<CatalogValidationResult> LoadAsync(AppFolders folders, CancellationToken cancellationToken)
    {
        var settingsFile = folders.ResolveData(Path.Combine("config", "settings.json"));
        var settings = File.Exists(settingsFile)
            ? JsonSerializer.Deserialize<AppSettings>(await File.ReadAllTextAsync(settingsFile, cancellationToken).ConfigureAwait(false), JsonInput) ?? new AppSettings()
            : new AppSettings();

        var loaded = await new CatalogService().LoadAndValidateAsync(
            folders.FindCatalog(settings.CatalogFilePath),
            folders.FindCatalog(settings.ProfilesFilePath),
            string.IsNullOrWhiteSpace(settings.LocalOverrideCatalogPath) ? null : folders.ResolveData(settings.LocalOverrideCatalogPath),
            cancellationToken).ConfigureAwait(false);

        // The readable files are then only empty placeholders; the real catalog is encrypted.
        return loaded.SoftwareCatalog.SchemaVersion == LockedSchemaVersion || loaded.ProfileCatalog.SchemaVersion == LockedSchemaVersion
            ? throw new InvalidOperationException("This copy is locked by the administrator lock, so its catalog and sets cannot be checked here.")
            : loaded;
    }

    private static async Task<int> ValidateAsync(AppFolders folders, CatalogValidationResult loaded, Request request, TextWriter output)
    {
        var onlineEntries = ReadOnlineCatalog(folders).Count;
        if (request.Json)
        {
            await WriteJsonAsync(output, new
            {
                valid = true,
                packages = loaded.SoftwareCatalog.Packages.Count,
                sets = loaded.ProfileCatalog.Profiles.Count,
                onlineEntries,
                warnings = loaded.Warnings
            }).ConfigureAwait(false);
            return Success;
        }

        await output.WriteLineAsync(
            $"OK: {loaded.SoftwareCatalog.Packages.Count} apps, {loaded.ProfileCatalog.Profiles.Count} sets, {onlineEntries} entries in the built-in catalog").ConfigureAwait(false);
        foreach (var warning in loaded.Warnings)
        {
            await output.WriteLineAsync($"Warning: {warning}").ConfigureAwait(false);
        }

        return Success;
    }

    private static async Task<int> SetsAsync(CatalogValidationResult loaded, Request request, TextWriter output)
    {
        var sets = loaded.ProfileCatalog.Profiles;
        if (request.Json)
        {
            await WriteJsonAsync(output, sets.Select(s => new { s.Id, s.Name, s.NameEn, s.Category, hasPassword = s.IsSealed, s.PackageIds, s.OptionalPackageIds })).ConfigureAwait(false);
            return Success;
        }

        foreach (var set in sets)
        {
            await output.WriteLineAsync($"{set.Id}\t{set.Name}\t{(set.IsSealed ? "has a password" : $"{set.PackageIds.Count} apps")}").ConfigureAwait(false);
        }

        return Success;
    }

    private static async Task<int> PlanAsync(CatalogValidationResult loaded, Request request, TextWriter output, TextWriter error)
    {
        var sets = loaded.ProfileCatalog.Profiles;
        var set = sets.FirstOrDefault(s => string.Equals(s.Id, request.Argument, StringComparison.OrdinalIgnoreCase));
        if (set is null or { IsSealed: true })
        {
            var message = set is null
                ? $"There is no set '{request.Argument}'. Known sets: {string.Join(", ", sets.Select(s => s.Id))}"
                : $"The set '{set.Id}' has a password, so its apps are not known here. Open it in the application.";
            if (request.Json)
            {
                await WriteJsonAsync(output, new { error = message }).ConfigureAwait(false);
            }

            await error.WriteLineAsync(message).ConfigureAwait(false);
            return Problem;
        }

        var phases = ExecutionPhasePlanner.Plan(DependencyResolver.ResolveExecutionOrder(loaded.SoftwareCatalog.Packages, set.PackageIds));
        var steps = phases.SelectMany(phase => phase.Packages.Select(package => new
        {
            package.Id,
            package.DisplayName,
            package.Version,
            package.InstallerType,
            phase.Elevated,
            addedAsPrerequisite = !set.PackageIds.Contains(package.Id, StringComparer.OrdinalIgnoreCase),
            file = NullIfEmpty(package.Source.RelativePath),
            wingetId = NullIfEmpty(package.Source.WingetId),
            downloadUrl = NullIfEmpty(package.Source.OfficialDownloadUrl),
            hasSha256 = !string.IsNullOrWhiteSpace(package.Source.Sha256),
            expectedPublisher = NullIfEmpty(package.Source.ExpectedPublisher)
        })).ToList();
        var administratorPrompts = phases.Count(p => p.Elevated);

        if (request.Json)
        {
            await WriteJsonAsync(output, new { set = set.Id, administratorPrompts, steps }).ConfigureAwait(false);
            return Success;
        }

        await output.WriteLineAsync($"{set.Name}: {steps.Count} apps, {administratorPrompts} administrator prompt(s)").ConfigureAwait(false);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            await output.WriteLineAsync(
                $"{i + 1,3}. {step.DisplayName} {step.Version} ({step.InstallerType}, {(step.Elevated ? "administrator" : "user")}{(step.addedAsPrerequisite ? ", prerequisite" : "")})").ConfigureAwait(false);
        }

        return Success;
    }

    private static async Task<int> SearchAsync(AppFolders folders, Request request, TextWriter output)
    {
        var found = ReadOnlineCatalog(folders)
            .Where(e => new[] { e.DisplayName, e.Vendor, e.WingetId, e.Category }.Any(t => t.Contains(request.Argument!, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (request.Json)
        {
            await WriteJsonAsync(output, found.Select(e => new { e.WingetId, e.DisplayName, e.Vendor, e.Version, e.Category, e.InstallScope })).ConfigureAwait(false);
            return Success;
        }

        foreach (var entry in found)
        {
            await output.WriteLineAsync($"{entry.WingetId}\t{entry.DisplayName}\t{entry.Category}").ConfigureAwait(false);
        }

        return Success;
    }

    // The application falls back to a short built-in list when this file is damaged; a check must report the damage instead.
    private static IReadOnlyList<OnlineCatalogEntry> ReadOnlineCatalog(AppFolders folders)
    {
        using (var document = JsonDocument.Parse(File.ReadAllText(folders.OnlineCatalogFile)))
        {
            if (document.RootElement.GetProperty("entries").GetArrayLength() == 0)
            {
                throw new InvalidOperationException($"'{folders.OnlineCatalogFile}' has no entries.");
            }
        }

        return WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(folders.OnlineCatalogFile);
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static Task WriteJsonAsync<T>(TextWriter output, T value) => output.WriteLineAsync(JsonSerializer.Serialize(value, JsonOutput));

    private sealed record Request(string Command, string? Argument, bool Json, string? Folder)
    {
        public static Request? Parse(IReadOnlyList<string> args)
        {
            var words = new List<string>();
            var json = false;
            string? folder = null;
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == "--json")
                {
                    json = true;
                }
                else if (args[i] == "--folder" && i + 1 < args.Count)
                {
                    folder = args[++i];
                }
                else if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    return null;
                }
                else
                {
                    words.Add(args[i]);
                }
            }

            return words switch
            {
                ["validate" or "sets"] => new Request(words[0], null, json, folder),
                ["plan" or "search", var argument] when !string.IsNullOrWhiteSpace(argument) => new Request(words[0], argument, json, folder),
                _ => null
            };
        }
    }
}
