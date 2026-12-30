using RolloutBay.Infrastructure.Environment;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class AppFoldersTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("rb-folders-").FullName;

    private string ProgramFiles => Path.Combine(_temp, "Program Files");
    private string LocalAppData => Path.Combine(_temp, "Local");
    private string InstallFolder => Path.Combine(ProgramFiles, "RolloutBay");
    private string InstalledData => Path.Combine(LocalAppData, "RolloutBay");

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private AppFolders Locate(string baseDirectory) => AppFolders.Locate(baseDirectory, ProgramFiles, LocalAppData);

    [Theory]
    [InlineData("")]
    [InlineData("\\")]
    public void InstalledCopy_KeepsDataInTheUserProfile(string ending)
    {
        var folders = Locate(InstallFolder.ToUpperInvariant() + ending);

        Assert.True(folders.IsInstalled);
        Assert.Equal(InstallFolder, folders.ProgramRoot, ignoreCase: true);
        Assert.Equal(InstalledData, folders.DataRoot);
        Assert.Equal(Path.Combine(InstalledData, "logs"), folders.ResolveData("logs"));
        Assert.Equal(@"D:\Paketler", folders.ResolveData(@"D:\Paketler"));
        Assert.Equal(Path.Combine(folders.ProgramRoot, "catalog", "online-office-catalog.json"), folders.OnlineCatalogFile);
    }

    [Fact]
    public void InstalledCopy_DoesNotSearchParentFolders()
    {
        Directory.CreateDirectory(Path.Combine(ProgramFiles, "catalog"));
        Directory.CreateDirectory(InstallFolder);

        Assert.Equal(InstallFolder, Locate(InstallFolder).ProgramRoot);
    }

    [Theory]
    [InlineData("RolloutBay2")]
    [InlineData(@"Baska\RolloutBay")]
    public void OtherFoldersInProgramFiles_ArePortable(string name)
    {
        var folder = Path.Combine(ProgramFiles, name);
        Directory.CreateDirectory(Path.Combine(folder, "catalog"));

        var folders = Locate(folder);

        Assert.False(folders.IsInstalled);
        Assert.Equal(folder, folders.DataRoot);
    }

    [Fact]
    public void PortableCopy_KeepsDataNextToTheProgram_AndFindsTheCatalogAboveABuildFolder()
    {
        var root = Path.Combine(_temp, "usb");
        var build = Path.Combine(root, "src", "bin", "Debug");
        Directory.CreateDirectory(Path.Combine(root, "catalog"));
        Directory.CreateDirectory(build);

        foreach (var start in new[] { root, build })
        {
            var folders = Locate(start);
            Assert.False(folders.IsInstalled);
            Assert.Equal(root, folders.ProgramRoot);
            Assert.Equal(root, folders.DataRoot);
        }
    }

    [Fact]
    public void EnsureUserCatalog_CopiesMissingFilesOnly()
    {
        Write(Path.Combine(InstallFolder, "catalog", "packages.sample.json"), "shipped packages");
        Write(Path.Combine(InstallFolder, "catalog", "profiles.sample.json"), "shipped profiles");
        Write(Path.Combine(InstalledData, "catalog", "packages.sample.json"), "user packages");

        Locate(InstallFolder).EnsureUserCatalog();

        Assert.Equal("user packages", File.ReadAllText(Path.Combine(InstalledData, "catalog", "packages.sample.json")));
        Assert.Equal("shipped profiles", File.ReadAllText(Path.Combine(InstalledData, "catalog", "profiles.sample.json")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(InstalledData, "catalog")).Length);
    }

    [Fact]
    public void CatalogToRead_IsTheShippedOne_UntilTheUserHasACopy()
    {
        const string name = @"catalog\packages.sample.json";
        Write(Path.Combine(InstallFolder, name), "shipped");
        Write(Path.Combine(InstallFolder, "catalog", "own.json"), "not a catalog of the user");
        var folders = Locate(InstallFolder);

        Assert.Equal(Path.Combine(InstallFolder, name), folders.FindCatalog(name));
        Assert.False(Directory.Exists(InstalledData));
        Assert.Equal(Path.Combine(InstalledData, "catalog", "own.json"), folders.FindCatalog(@"catalog\own.json"));
        Assert.Equal(@"D:\Paketler\packages.sample.json", folders.FindCatalog(@"D:\Paketler\packages.sample.json"));

        Write(Path.Combine(InstalledData, name), "user");
        Assert.Equal(Path.Combine(InstalledData, name), folders.FindCatalog(name));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("security.policy.json")]
    [InlineData("rolloutbay.vault.enc")]
    [InlineData("rolloutbay.kiosk.signed.json")]
    public void CanImport_OnlyOnTheFirstRunOfAnInstalledCopy(string existingFile)
    {
        var folders = Locate(InstallFolder);
        Assert.True(folders.CanImport);

        Write(Path.Combine(InstalledData, "config", existingFile), "{}");
        Assert.False(folders.CanImport);

        var portable = Path.Combine(_temp, "usb");
        Directory.CreateDirectory(Path.Combine(portable, "catalog"));
        Assert.False(Locate(portable).CanImport);
    }

    [Theory]
    [InlineData("settings.json", true, false)]
    [InlineData("security.policy.json", true, true)]
    [InlineData("rolloutbay.vault.enc", true, true)]
    [InlineData(null, false, false)]
    public void DataOfAnEarlierCopyInTheProgramFolder_IsNoticed(string? file, bool hasData, bool isLocked)
    {
        if (file is not null)
        {
            Write(Path.Combine(InstallFolder, "config", file), "{}");
        }

        var folders = Locate(InstallFolder);

        Assert.Equal((hasData, isLocked), (folders.HasDataInProgramFolder, folders.IsProgramFolderLocked));
    }
}
