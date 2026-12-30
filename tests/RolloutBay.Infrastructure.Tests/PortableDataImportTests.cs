using System.Diagnostics;
using System.Text.Json.Nodes;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Security;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class PortableDataImportTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("rb-import-").FullName;
    private readonly string _old;
    private readonly string _data;
    private readonly AppFolders _folders;

    public PortableDataImportTests()
    {
        _old = Path.Combine(_temp, "Eski Klasör");
        var programFiles = Path.Combine(_temp, "Program Files");
        _folders = AppFolders.Locate(Path.Combine(programFiles, "RolloutBay"), programFiles, Path.Combine(_temp, "Local"));
        _data = _folders.DataRoot;
        WriteOld(@"catalog\packages.sample.json", """{ "packages": [] }""");
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private void WriteOld(string relative, string text) => Write(Path.Combine(_old, relative), text);

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string ReadNew(string relative) => File.ReadAllText(Path.Combine(_data, relative));

    private Dictionary<string, string> SnapshotOld() =>
        Directory.GetFiles(_old, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);

    [Fact]
    public async Task CopiesUserData_AndLeavesTheOldFolderUnchanged()
    {
        WriteOld(@"config\settings.json", """{ "language": "en-US" }""");
        WriteOld(@"installers\alt\setup.exe", "installer");
        WriteOld(@"logs\a.jsonl", "log");
        WriteOld(@"reports\r.json", "report");
        WriteOld(@"catalog\online-office-catalog.json", "old built-in catalog");
        WriteOld(@"catalog\schemas\packages.schema.json", "schema");
        WriteOld("RolloutBay.Worker.exe", "old program");
        var before = SnapshotOld();

        var result = await PortableDataImport.CopyAsync(_old, _folders);

        Assert.Equal(before, SnapshotOld());
        Assert.Equal(5, result.CopiedFiles);
        Assert.Equal("installer", ReadNew(@"installers\alt\setup.exe"));
        Assert.Equal("log", ReadNew(@"logs\a.jsonl"));
        Assert.Equal("report", ReadNew(@"reports\r.json"));
        Assert.False(File.Exists(Path.Combine(_data, "catalog", "online-office-catalog.json")));
        Assert.False(File.Exists(Path.Combine(_data, "RolloutBay.Worker.exe")));
        Assert.Equal(["catalog", "config", "installers", "logs", "reports"], Directory.GetDirectories(_data).Select(Path.GetFileName).Order());
        Assert.False(_folders.CanImport);
    }

    [Fact]
    public async Task PathsIntoTheOldFolder_PointToTheCopies()
    {
        var oldInstallers = Path.Combine(_old, "installers");
        var elsewhere = Path.Combine(_temp, "baska yer");
        Directory.CreateDirectory(elsewhere);
        WriteOld(@"paketler\x.exe", "x");
        WriteOld(@"eski raporlar\r.json", "r");
        WriteOld(@"config\settings.json", new JsonObject
        {
            ["localCacheDirectory"] = oldInstallers.ToUpperInvariant(),
            ["logsDirectory"] = "logs",
            ["reportsDirectory"] = "eski raporlar",
            ["localOverrideCatalogPath"] = @"..\baska yer",
            ["language"] = "tr-TR",
            ["sourceLocations"] = new JsonArray(
                new JsonObject { ["path"] = Path.Combine(oldInstallers, "alt") },
                new JsonObject { ["path"] = Path.Combine(_old, "paketler") },
                new JsonObject { ["path"] = _old },
                new JsonObject { ["path"] = oldInstallers + "-yedek" },
                new JsonObject { ["path"] = @"\\nas\paylasim" })
        }.ToJsonString());
        WriteOld(@"catalog\packages.sample.json", new JsonObject
        {
            ["packages"] = new JsonArray(new JsonObject { ["source"] = new JsonObject { ["customSourceDirectory"] = oldInstallers } })
        }.ToJsonString());

        var result = await PortableDataImport.CopyAsync(_old, _folders);

        Assert.Equal([oldInstallers + "-yedek"], result.MissingFolders);
        var settings = JsonNode.Parse(ReadNew(@"config\settings.json"))!;
        Assert.Equal(Path.Combine(_data, "installers"), (string?)settings["localCacheDirectory"], ignoreCase: true);
        Assert.Equal("logs", (string?)settings["logsDirectory"]);
        Assert.Equal("eski raporlar", (string?)settings["reportsDirectory"]);
        Assert.Equal("r", ReadNew(@"eski raporlar\r.json"));
        Assert.Equal("x", ReadNew(@"paketler\x.exe"));
        Assert.Equal(elsewhere, (string?)settings["localOverrideCatalogPath"]);
        Assert.Equal("tr-TR", (string?)settings["language"]);
        Assert.Equal(
            [Path.Combine(_data, "installers", "alt"), Path.Combine(_data, "paketler"), _old, oldInstallers + "-yedek", @"\\nas\paylasim"],
            settings["sourceLocations"]!.AsArray().Select(s => (string?)s!["path"]));
        var package = JsonNode.Parse(ReadNew(@"catalog\packages.sample.json"))!["packages"]![0]!;
        Assert.Equal(Path.Combine(_data, "installers"), (string?)package["source"]!["customSourceDirectory"]);
    }

    [Fact]
    public async Task SignedLockFiles_AreCopiedByteForByte()
    {
        var policy = $$"""{   "x": "{{_old.Replace(@"\", @"\\")}}\\installers" }""";
        WriteOld(@"config\security.policy.json", policy);
        WriteOld(@"config\rolloutbay.vault.enc", "vault");
        WriteOld(@"config\rolloutbay.kiosk.signed.json", policy);

        await PortableDataImport.CopyAsync(_old, _folders);

        Assert.Equal(policy, ReadNew(@"config\security.policy.json"));
        Assert.Equal(policy, ReadNew(@"config\rolloutbay.kiosk.signed.json"));
        Assert.Equal("vault", ReadNew(@"config\rolloutbay.vault.enc"));
    }

    [Fact]
    public async Task DamagedJson_IsCopiedUnchanged()
    {
        WriteOld(@"config\settings.json", "{ bozuk");

        await PortableDataImport.CopyAsync(_old, _folders);

        Assert.Equal("{ bozuk", ReadNew(@"config\settings.json"));
    }

    [Fact]
    public async Task ExistingFiles_AreNeverOverwritten()
    {
        Write(Path.Combine(_data, @"catalog\packages.sample.json"), "mine");

        var result = await PortableDataImport.CopyAsync(_old, _folders);

        Assert.Equal("mine", ReadNew(@"catalog\packages.sample.json"));
        Assert.Equal((0, 1), (result.CopiedFiles, result.KeptExisting));
    }

    [Fact]
    public async Task FailedCopy_LeavesNoData_AndCanBeRepeated()
    {
        WriteOld(@"config\settings.json", "{}");
        WriteOld(@"reports\locked.json", "report");
        using (new FileStream(Path.Combine(_old, @"reports\locked.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => PortableDataImport.CopyAsync(_old, _folders));
        }

        Assert.True(_folders.CanImport);
        Assert.Empty(Directory.GetFileSystemEntries(_data));

        await PortableDataImport.CopyAsync(_old, _folders);
        Assert.Equal("report", ReadNew(@"reports\locked.json"));
    }

    [Fact]
    public async Task LeftoverOfAnInterruptedCopy_IsNotUsed()
    {
        Write(Path.Combine(_data, @".import\installers\half.exe"), "half");

        await PortableDataImport.CopyAsync(_old, _folders);

        Assert.False(Directory.Exists(Path.Combine(_data, ".import")));
        Assert.False(Directory.Exists(Path.Combine(_data, "installers")));
    }

    [Fact]
    public async Task Links_AreSkippedAndCounted()
    {
        var outside = Path.Combine(_temp, "baska");
        Write(Path.Combine(outside, "private.txt"), "private");
        Directory.CreateDirectory(Path.Combine(_old, "installers"));
        var link = Path.Combine(_old, "installers", "link");
        WriteOld(@"config\settings.json", new JsonObject { ["localCacheDirectory"] = @"installers\link" }.ToJsonString());
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!)
        {
            await mklink.WaitForExitAsync();
            Assert.Equal(0, mklink.ExitCode);
        }

        var result = await PortableDataImport.CopyAsync(_old, _folders);

        Assert.Equal(1, result.SkippedLinks);
        // The files behind the link were not copied, so the setting must keep pointing to them.
        Assert.Equal(link, (string?)JsonNode.Parse(ReadNew(@"config\settings.json"))!["localCacheDirectory"]);
        Assert.False(Directory.Exists(Path.Combine(_data, "installers", "link")));
        Directory.Delete(link);
    }

    [Fact]
    public async Task UnsuitableFolders_AreRejected()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_temp, "bos")).FullName;
        Assert.Equal(PortableDataProblem.NotRolloutBay, PortableDataImport.Check(empty, _folders));
        Assert.Equal(PortableDataProblem.NotRolloutBay, PortableDataImport.Check(Path.Combine(_temp, "yok"), _folders));

        Write(Path.Combine(_data, @"catalog\packages.sample.json"), "{}");
        Assert.Equal(PortableDataProblem.OverlapsNewFolder, PortableDataImport.Check(_data, _folders));
        Write(Path.Combine(_temp, @"catalog\packages.sample.json"), "{}");
        Assert.Equal(PortableDataProblem.OverlapsNewFolder, PortableDataImport.Check(_temp, _folders));

        Assert.Equal(PortableDataProblem.None, PortableDataImport.Check(_old, _folders));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PortableDataImport.CopyAsync(empty, _folders));

        Write(Path.Combine(_data, @"config\settings.json"), "{}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => PortableDataImport.CopyAsync(_old, _folders));
    }

    [Fact]
    public async Task NotEnoughSpace_StopsBeforeCopying()
    {
        await Assert.ThrowsAsync<IOException>(() => PortableDataImport.CopyAsync(_old, _folders, _ => 1));

        Assert.False(Directory.Exists(_data));
    }

    [Fact]
    public async Task CopyInterruptedWhileFilesAppear_IsCompletedLater()
    {
        WriteOld(@"config\settings.json", "{}");
        WriteOld(@"config\security.policy.json", "policy");
        WriteOld(@"config\rolloutbay.vault.enc", "vault");
        // A folder with the name of the vault file makes the move fail in the middle of the lock files.
        var obstacle = Directory.CreateDirectory(Path.Combine(_data, "config", "rolloutbay.vault.enc")).FullName;

        await Assert.ThrowsAnyAsync<Exception>(() => PortableDataImport.CopyAsync(_old, _folders));

        // The policy comes first: without its vault the application stays locked instead of starting unprotected.
        Assert.Equal("policy", ReadNew(@"config\security.policy.json"));
        Assert.False(File.Exists(Path.Combine(_data, "config", "settings.json")));
        Assert.True(PortableDataImport.HasUnfinishedCopy(_folders));

        PortableDataImport.DiscardStaging(_folders);
        Directory.Delete(obstacle);
        await PortableDataImport.FinishAsync(_folders);

        Assert.False(PortableDataImport.HasUnfinishedCopy(_folders));
        Assert.Equal("vault", ReadNew(@"config\rolloutbay.vault.enc"));
        Assert.True(File.Exists(Path.Combine(_data, "config", "settings.json")));
    }

    [Fact]
    public async Task LeftoverIsRemoved_BeforeTheFreeSpaceIsMeasured()
    {
        var leftover = Path.Combine(_data, ".import");
        Write(Path.Combine(leftover, "half.exe"), "half");

        await PortableDataImport.CopyAsync(_old, _folders, _ => Directory.Exists(leftover) ? 0 : long.MaxValue);

        Assert.False(_folders.CanImport && Directory.Exists(leftover));
        Assert.True(File.Exists(Path.Combine(_data, "catalog", "packages.sample.json")));
    }

    [Fact]
    public void OnlyOneWindow_CanImportAtATime()
    {
        using (var first = PortableDataImport.TryLock(_folders))
        {
            Assert.NotNull(first);
            Assert.Null(PortableDataImport.TryLock(_folders));
        }

        using var next = PortableDataImport.TryLock(_folders);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task LockedCopy_StaysLocked_AndItsSealedPathsPointToTheNewFolder()
    {
        const string passphrase = "Strong!Pass2026";
        var oldInstallers = Path.Combine(_old, "installers");
        WriteOld(@"installers\setup.exe", "setup");
        var catalog = new SoftwareCatalog
        {
            Packages = [new PackageDefinition { Id = "a", DisplayName = "A", Source = new PackageSource { CustomSourceDirectory = oldInstallers } }]
        };
        var settings = new JsonObject { ["localCacheDirectory"] = oldInstallers }.ToJsonString();
        using (var old = new AdminLockService(_old, Path.Combine(_temp, "anchors"), kdfIterations: 10_000))
        {
            var enabled = await old.EnableAsync(
                passphrase,
                new AdminLockRules(),
                new AdminVaultPayload { SoftwareCatalog = catalog, ProtectedSettingsJson = settings },
                new PublicKioskBundlePayload { ApprovedPackages = catalog, RuntimeSettingsJson = settings });
            Assert.True(enabled.Succeeded, enabled.Message);
        }

        await PortableDataImport.CopyAsync(_old, _folders);

        using var copy = new AdminLockService(_data, Path.Combine(_temp, "anchors"), kdfIterations: 10_000);
        Assert.Equal(AdminLockState.Locked, copy.GetStatus().State);
        var (loaded, bundle, error) = await copy.LoadVerifiedKioskBundleAsync();
        Assert.True(loaded, error);
        var newInstallers = Path.Combine(_data, "installers");
        var mapped = JsonNode.Parse(PortableDataImport.MapPaths(bundle!.RuntimeSettingsJson, _folders))!;
        Assert.Equal(newInstallers, (string?)mapped["localCacheDirectory"]);
        var package = Assert.Single(PortableDataImport.MapPaths(bundle.ApprovedPackages, _folders).Packages);
        Assert.Equal(("a", newInstallers), (package.Id, package.Source.CustomSourceDirectory));
        Assert.True((await copy.UnlockWithPassphraseAsync(passphrase)).Succeeded);
    }

    [Fact]
    public void WithoutAnImport_PathsStayAsTheyAre()
    {
        var json = new JsonObject { ["localCacheDirectory"] = Path.Combine(_old, "installers") }.ToJsonString();
        var catalog = new SoftwareCatalog();

        Assert.Same(json, PortableDataImport.MapPaths(json, _folders));
        Assert.Same(catalog, PortableDataImport.MapPaths(catalog, _folders));
    }

    [Fact]
    public void ObstructedLock_IsReportedInsteadOfThrowing()
    {
        Directory.CreateDirectory(Path.Combine(_data, ".import.lock"));

        Assert.Null(PortableDataImport.TryLock(_folders));
    }

    [Fact]
    public async Task Settings_AppearOnlyAfterEverythingElse()
    {
        WriteOld(@"config\settings.json", "{}");
        WriteOld(@"installers\setup.exe", "setup");
        Directory.CreateDirectory(Path.Combine(_data, "installers", "setup.exe"));

        await Assert.ThrowsAnyAsync<Exception>(() => PortableDataImport.CopyAsync(_old, _folders));

        Assert.False(File.Exists(Path.Combine(_data, "config", "settings.json")));
    }

    [Theory]
    [InlineData("[]", "installers")]
    [InlineData("[\"\"]", "installers")]
    [InlineData("[\"\"]", @"{old}\baska")]
    [InlineData("[\"C:\\\\\"]", @"C:\bir klasor\uzun bir yol\uzun bir yol\uzun bir yol\uzun bir yol\uzun bir yol\uzun bir yol\uzun bir yol\son")]
    public void ManipulatedPathMap_CannotRedirectSealedPaths(string copied, string sealedPath)
    {
        WriteOld(@"installers\x.exe", "x");
        var source = _old.Replace(@"\", @"\\");
        WriteSealedPathMap($$"""{ "source": "{{source}}", "copied": {{copied}}, "skipped": [] }""");
        var json = new JsonObject { ["localCacheDirectory"] = sealedPath.Replace("{old}", _old) }.ToJsonString();

        Assert.Equal(json, PortableDataImport.MapPaths(json, _folders));
    }

    [Fact]
    public async Task FoldersNamedOnlyInTheSealedSettings_AreCopied()
    {
        WriteOld(@"paketler\x.exe", "x");
        WriteOld(@"ozel\y.exe", "y");
        var settings = new JsonObject { ["localCacheDirectory"] = Path.Combine(_old, "paketler") }.ToJsonString();
        var catalog = new SoftwareCatalog
        {
            Packages = [new PackageDefinition { Id = "a", DisplayName = "A", Source = new PackageSource { CustomSourceDirectory = Path.Combine(_old, "ozel") } }]
        };
        using (var old = new AdminLockService(_old, Path.Combine(_temp, "anchors"), kdfIterations: 10_000))
        {
            Assert.True((await old.EnableAsync(
                "Strong!Pass2026",
                new AdminLockRules(),
                new AdminVaultPayload { SoftwareCatalog = catalog, ProtectedSettingsJson = settings },
                new PublicKioskBundlePayload { ApprovedPackages = catalog, RuntimeSettingsJson = settings })).Succeeded);
        }

        await PortableDataImport.CopyAsync(_old, _folders);

        Assert.Equal("x", ReadNew(@"paketler\x.exe"));
        Assert.Equal("y", ReadNew(@"ozel\y.exe"));
        Assert.Equal(Path.Combine(_data, "paketler"), (string?)JsonNode.Parse(PortableDataImport.MapPaths(settings, _folders))!["localCacheDirectory"]);
    }

    [Fact]
    public async Task PathMap_IsReplacedByANewImport_AndEndsWhenThePathsAreSavedAgain()
    {
        WriteSealedPathMap("""{ "source": "E:\\eski", "copied": ["installers"], "skipped": [] }""");
        var json = new JsonObject { ["localCacheDirectory"] = Path.Combine(_old, "installers") }.ToJsonString();
        WriteOld(@"config\rolloutbay.vault.enc", "vault");

        await PortableDataImport.CopyAsync(_old, _folders);
        Assert.NotEqual(json, PortableDataImport.MapPaths(json, _folders));

        PortableDataImport.ForgetPathMap(_folders);
        Assert.Equal(json, PortableDataImport.MapPaths(json, _folders));
    }

    [Fact]
    public async Task FileOpenedBrieflyByAnotherProgram_DoesNotDiscardThePreparedCopy()
    {
        WriteOld(@"installers\setup.exe", "setup");
        var staged = Path.Combine(_data, ".import", "installers", "setup.exe");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var scanner = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var open = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    await Task.Delay(1500);
                    return true;
                }
                catch (IOException)
                {
                    // Not copied yet.
                }
            }

            return false;
        });

        for (var i = 0; i < 300; i++)
        {
            WriteOld($@"reports\{i}.json", "report");
        }

        await PortableDataImport.CopyAsync(_old, _folders);

        Assert.True(await scanner);
        Assert.Equal("setup", ReadNew(@"installers\setup.exe"));
    }

    [Fact]
    public async Task UnlockedCopy_NeedsNoPathMap()
    {
        await PortableDataImport.CopyAsync(_old, _folders);

        Assert.False(File.Exists(Path.Combine(_data, "config", "imported-paths.dpapi")));
    }

    // Sealed like a real one, so that the checks behind the seal are tested and not only the seal.
    private void WriteSealedPathMap(string json)
    {
        var protect = typeof(PortableDataImport).Assembly.GetType("RolloutBay.Infrastructure.Security.DpapiHelper")!.GetMethod("ProtectCurrentUser")!;
        Directory.CreateDirectory(Path.Combine(_data, "config"));
        File.WriteAllBytes(
            Path.Combine(_data, "config", "imported-paths.dpapi"),
            (byte[])protect.Invoke(null, [System.Text.Encoding.UTF8.GetBytes(json), System.Text.Encoding.UTF8.GetBytes("RolloutBay.ImportedPaths.DPAPI.v1")])!);
    }
}
