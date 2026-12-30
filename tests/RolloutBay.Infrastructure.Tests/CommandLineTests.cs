using System.Text.Json;
using RolloutBay.Cli;
using RolloutBay.Infrastructure.Environment;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>The command line is for scripts and AI agents: stable exit codes, JSON on request, and it never changes anything.</summary>
public sealed class CommandLineTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-cli-").FullName;

    public CommandLineTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "catalog"));
        Write("packages.sample.json", """
            {"schemaVersion":"1.0","packages":[
              {"id":"viewer","displayName":"Viewer","version":"2.0","installerType":"Msi","scope":"PerMachine","requiresElevation":true,
               "prerequisites":["runtime"],"source":{"relativePath":"viewer.msi","sha256":"AB"}},
              {"id":"runtime","displayName":"Runtime","version":"1.0","installerType":"WinGet","scope":"PerMachine","requiresElevation":true,
               "source":{"wingetId":"Contoso.Runtime"}},
              {"id":"chat","displayName":"Chat","version":"3.0","installerType":"ExeCustom","scope":"PerUser","requiresElevation":false,
               "source":{"relativePath":"chat.exe"}}]}
            """);
        Write("profiles.sample.json", """
            {"schemaVersion":"1.0","profiles":[{"id":"office","name":"Ofis","nameEn":"Office","description":"","packageIds":["viewer","chat"]}]}
            """);
        Write("online-office-catalog.json", """
            {"entries":[{"wingetId":"7zip.7zip","displayName":"7-Zip","vendor":"Igor Pavlov","version":"26","category":"Araçlar","sourceLabel":"WinGet"},
                        {"wingetId":"VideoLAN.VLC","displayName":"VLC","vendor":"VideoLAN","version":"3","category":"Medya","sourceLabel":"WinGet"}]}
            """);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Validate_reports_a_healthy_folder()
    {
        var (code, output, _) = await Run("validate", "--json");

        Assert.Equal(0, code);
        Assert.True(output.GetProperty("valid").GetBoolean());
        Assert.Equal(3, output.GetProperty("packages").GetInt32());
        Assert.Equal(1, output.GetProperty("sets").GetInt32());
    }

    [Fact]
    public async Task Validate_fails_when_a_set_names_an_unknown_app()
    {
        Write("profiles.sample.json", """{"profiles":[{"id":"office","name":"Ofis","packageIds":["missing"]}]}""");

        var (code, output, _) = await Run("validate", "--json");

        Assert.Equal(1, code);
        Assert.False(output.GetProperty("valid").GetBoolean());
        Assert.Contains("missing", output.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    public async Task Unreadable_catalog_is_a_failure_and_not_a_crash(string content)
    {
        Write("packages.sample.json", content);

        var (code, _, _) = await Run("validate", "--json");

        Assert.Equal(1, code);
    }

    [Fact]
    public async Task Plan_adds_prerequisites_first_and_counts_administrator_prompts()
    {
        var (code, output, _) = await Run("plan", "office", "--json");

        Assert.Equal(0, code);
        var steps = output.GetProperty("steps").EnumerateArray().ToList();
        var ids = steps.Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Equal(3, ids.Count);
        Assert.True(ids.IndexOf("runtime") < ids.IndexOf("viewer"));
        Assert.Equal(1, output.GetProperty("administratorPrompts").GetInt32());
        Assert.False(steps.Single(s => s.GetProperty("id").GetString() == "chat").GetProperty("elevated").GetBoolean());
        Assert.Equal("Contoso.Runtime", steps.Single(s => s.GetProperty("id").GetString() == "runtime").GetProperty("wingetId").GetString());
    }

    [Fact]
    public async Task Plan_for_an_unknown_set_names_the_known_ones()
    {
        var (code, _, error) = await Run("plan", "nope");

        Assert.Equal(1, code);
        Assert.Contains("office", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_set_with_a_password_gives_nothing_away()
    {
        Write("profiles.sample.json", """
            {"profiles":[{"id":"it","name":"IT","packageIds":["viewer"],"protection":{"iterations":600000,"salt":"AA==","nonce":"AA==","tag":"AA==","data":"AA=="}}]}
            """);

        var (planned, output, _) = await Run("plan", "it", "--json");
        Assert.Equal(1, planned);
        Assert.Contains("password", output.GetProperty("error").GetString(), StringComparison.Ordinal);

        var (_, sets, _) = await Run("sets", "--json");
        Assert.True(sets[0].GetProperty("hasPassword").GetBoolean());
        Assert.Equal(0, sets[0].GetProperty("packageIds").GetArrayLength());
    }

    [Fact]
    public async Task Sets_and_search_list_what_is_there()
    {
        var (_, sets, _) = await Run("sets", "--json");
        var (_, found, _) = await Run("search", "vlc", "--json");
        var (none, _, _) = await Run("search", "yok-boyle-bir-sey", "--json");

        Assert.Equal("office", sets.EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal("VideoLAN.VLC", found.EnumerateArray().Single().GetProperty("wingetId").GetString());
        Assert.Equal(0, none);
    }

    [Theory]
    [InlineData("install", "office")]
    [InlineData("plan")]
    [InlineData("validate", "--unknown")]
    [InlineData("validate", "extra")]
    [InlineData]
    public async Task Wrong_usage_returns_two(params string[] args)
    {
        var (code, _, error) = await Run(args);

        Assert.Equal(2, code);
        Assert.Contains("rolloutbay", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_copy_protected_by_the_administrator_lock_is_not_called_healthy()
    {
        Write("packages.sample.json", """{"schemaVersion":"1.0-vault-locked","packages":[]}""");
        Write("profiles.sample.json", """{"schemaVersion":"1.0-vault-locked","profiles":[]}""");

        var (code, output, _) = await Run("validate", "--json");

        Assert.Equal(1, code);
        Assert.False(output.GetProperty("valid").GetBoolean());
        Assert.Contains("locked", output.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_installed_copy_can_be_checked_before_the_application_was_opened()
    {
        var data = Path.Combine(_root, "user data");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = await CommandLine.RunAsync(["validate"], output, error, new AppFolders(_root, data, IsInstalled: true));

        Assert.True(code == 0, error.ToString());
        Assert.StartsWith("OK: 3 apps, 1 sets", output.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public async Task No_command_changes_the_folder()
    {
        var before = Snapshot();
        foreach (var args in new string[][] { ["validate"], ["sets"], ["plan", "office"], ["search", "7"] })
        {
            Assert.Equal(0, (await Run(args)).Code);
        }

        Assert.Equal(before, Snapshot());
    }

    private string Snapshot() => string.Join('\n', Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(p => $"{p}|{File.GetLastWriteTimeUtc(p).Ticks}"));

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_root, "catalog", name), content);

    private async Task<(int Code, JsonElement Output, string Error)> Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await CommandLine.RunAsync(args.Length == 0 ? args : [.. args, "--folder", _root], output, error);
        var json = args.Contains("--json") && output.ToString().Length > 0
            ? JsonElement.Parse(output.ToString())
            : default;
        return (code, json, error.ToString());
    }
}
