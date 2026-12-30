using System.Runtime.InteropServices;
using RolloutBay.Domain.Enums;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class LocalAndNetworkImportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("rb-import-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Msi_details_come_from_the_package_and_not_from_the_file_name()
    {
        CreateMsi(Path.Combine(_folder, "setup_x64_123.msi"), "Contoso Viewer", "Contoso Ltd", "4.5.6");

        var found = Assert.Single(await LocalFolderImportService.ScanFolderAsync(_folder));
        var package = await Import(found);

        Assert.Equal(("Contoso Viewer", "Contoso Ltd", "4.5.6"), (found.DisplayName, found.Vendor, found.Version));
        // Windows registers the app under this name, so only this rule can tell that it is installed.
        Assert.Equal("contoso viewer*", package.Detection!.Target, ignoreCase: true);
    }

    [Fact]
    public async Task A_damaged_msi_falls_back_to_the_file_name()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "Acme_2.1.msi"), "not an msi");

        var found = Assert.Single(await LocalFolderImportService.ScanFolderAsync(_folder));

        Assert.Equal(("Acme", "2.1"), (found.DisplayName, found.Version));
    }

    [Fact]
    public async Task Two_files_with_the_same_product_name_stay_two_apps()
    {
        CreateMsi(Path.Combine(_folder, "viewer-x64.msi"), "Contoso Viewer", "Contoso", "1.0");
        CreateMsi(Path.Combine(_folder, "viewer-x86.msi"), "Contoso Viewer", "Contoso", "1.0");

        var found = await LocalFolderImportService.ScanFolderAsync(_folder);

        Assert.Equal(2, found.Select(f => f.SuggestedId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(found, f => Assert.StartsWith("Contoso Viewer", f.DisplayName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_imported_file_is_always_pinned_by_its_hash()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "tool.exe"), "content");
        var found = Assert.Single(await LocalFolderImportService.ScanFolderAsync(_folder, computeSha256: false));
        Assert.Null(found.Sha256Hex);

        var package = await Import(found, PackageOrigin.NasImported);

        Assert.Equal(64, package.Source.Sha256!.Length);
        Assert.Equal(PackageOrigin.NasImported, package.Source.Origin);
    }

    [Fact]
    public async Task A_file_that_disappears_before_the_import_is_an_error()
    {
        var file = Path.Combine(_folder, "tool.exe");
        await File.WriteAllTextAsync(file, "content");
        var found = Assert.Single(await LocalFolderImportService.ScanFolderAsync(_folder, computeSha256: false));
        File.Delete(file);

        await Assert.ThrowsAnyAsync<IOException>(() => Import(found, PackageOrigin.NasImported));
    }

    [Fact]
    public async Task Copying_never_replaces_the_installer_of_another_app()
    {
        var store = Path.Combine(_folder, "store");
        var packages = new List<Domain.Models.PackageDefinition>();
        foreach (var name in new[] { "alpha", "beta" })
        {
            var source = Directory.CreateDirectory(Path.Combine(_folder, name)).FullName;
            CreateMsi(Path.Combine(source, "setup.msi"), name, "Contoso", "1.0");
            var item = Assert.Single(await LocalFolderImportService.ScanFolderAsync(source));

            // The second import of the same file finds its own copy and needs no further one.
            for (var i = 0; i < 2; i++)
            {
                packages.Add(await LocalFolderImportService.BuildPackageAsync(
                    item, item.DisplayName, item.Vendor, item.Version, item.Category, item.SuggestedSilentArgs,
                    FolderImportMode.CopyToTargetFolder, store));
            }
        }

        foreach (var package in packages)
        {
            var copy = Path.Combine(package.Source.CustomSourceDirectory!, package.Source.RelativePath!);
            Assert.True(await new Security.Sha256IntegrityVerifier().VerifySha256Async(copy, package.Source.Sha256!));
        }

        Assert.Equal(2, Directory.EnumerateFiles(store, "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public void A_share_that_nobody_opened_is_not_reported_as_connected() =>
        Assert.False(NasConnectionService.IsConnected(@"\\rolloutbay-no-such-server\apps"));

    [Theory]
    [InlineData(@"\\nas\apps", @"\\nas\apps")]
    [InlineData(@"\\nas\apps\", @"\\nas\apps")]
    [InlineData(@"\\nas\apps\office\2026", @"\\nas\apps")]
    [InlineData(@"\\nas", null)]
    [InlineData(@"C:\apps", null)]
    [InlineData(@"\\?\C:\apps", null)]
    [InlineData(@"\\.\pipe\x", null)]
    public void Credentials_are_sent_to_the_share_itself(string path, string? share) =>
        Assert.Equal(share, NasConnectionService.GetShareRoot(path));

    [Fact]
    public void Connection_messages_follow_the_language()
    {
        Assert.Contains("boş", NasConnectionService.TestAndConnect(" ").Message, StringComparison.Ordinal);
        Assert.Contains("folder", NasConnectionService.TestAndConnect(" ", turkish: false).Message, StringComparison.Ordinal);
        Assert.Contains("password", NasConnectionService.DescribeError(1326, turkish: false), StringComparison.Ordinal);
        Assert.Contains("parola", NasConnectionService.DescribeError(1326, turkish: true), StringComparison.Ordinal);
    }

    private static Task<Domain.Models.PackageDefinition> Import(DiscoveredLocalInstaller item, PackageOrigin origin = PackageOrigin.ManualLocal) =>
        LocalFolderImportService.BuildPackageAsync(
            item, item.DisplayName, item.Vendor, item.Version, item.Category, item.SuggestedSilentArgs,
            FolderImportMode.UseExistingLocation, null, origin);

    private static void CreateMsi(string path, string name, string manufacturer, string version)
    {
        dynamic installer = Activator.CreateInstance(Type.GetTypeFromProgID("WindowsInstaller.Installer", throwOnError: true)!)!;
        dynamic database = installer.OpenDatabase(path, 3); // 3 = create
        Execute(database, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL LOCALIZABLE PRIMARY KEY `Property`)");
        foreach (var (key, value) in new[] { ("ProductName", name), ("Manufacturer", manufacturer), ("ProductVersion", version) })
        {
            Execute(database, $"INSERT INTO `Property` (`Property`, `Value`) VALUES ('{key}', '{value}')");
        }

        database.Commit();
        Marshal.FinalReleaseComObject(database);
        Marshal.FinalReleaseComObject(installer);
    }

    private static void Execute(dynamic database, string sql)
    {
        dynamic view = database.OpenView(sql);
        view.Execute();
        view.Close();
        Marshal.FinalReleaseComObject(view);
    }
}
