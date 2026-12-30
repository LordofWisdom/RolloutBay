using RolloutBay.Infrastructure.Detection;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class InstalledIconTests
{
    [Theory]
    [InlineData("""C:\App\app.exe""", """C:\App\app.exe""", 0)]
    [InlineData("""
        "C:\App\app.exe",-101
        """, """C:\App\app.exe""", -101)]
    [InlineData("""C:\App\app.exe,0""", """C:\App\app.exe""", 0)]
    [InlineData("C:/App/app.ico", """C:\App\app.ico""", 0)]
    [InlineData("""C:\App, Inc\app.exe""", """C:\App, Inc\app.exe""", 0)]
    public void DisplayIcon_IsRead(string value, string path, int index) => Assert.Equal(new IconLocation(path, index), InstalledIconFinder.ParseDisplayIcon(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("""\\server\share\app.exe""")]
    [InlineData("//server/share/app.exe")]
    [InlineData("""\\?\C:\app.exe""")]
    [InlineData("app.exe")]
    [InlineData("https://example.org/a.ico")]
    [InlineData("""C:\a.exe:stream""")]
    public void DisplayIcon_ElsewhereIsIgnored(string? value) => Assert.Null(InstalledIconFinder.ParseDisplayIcon(value));

    [Fact]
    public void ProductCode_IsPackedLikeWindowsInstallerDoes()
    {
        Assert.Equal("87654321DCBAFE122143658709BADCFE", InstalledIconFinder.PackProductCode("{12345678-ABCD-21EF-1234-56789 0ABCDEF}".Replace(" ", "", StringComparison.Ordinal)));
        Assert.Null(InstalledIconFinder.PackProductCode("7-Zip"));
    }

    [Theory]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0…", "Microsoft Windows Desktop Runtime - 8.0.26 (x64)", true)]
    [InlineData("7-Zip 26.03 (x64)", "7-zip 26.03 (x64)", true)]
    [InlineData("7-Zip", "7-Zip 26.03", false)]
    [InlineData("…", "Anything", false)]
    public void ShortenedNames_AreRecognised(string shown, string displayName, bool expected) => Assert.Equal(expected, InstalledIconFinder.IsSameName(displayName, shown));

    [Fact]
    public void TheProgramOfTheApp_IsChosen_NotItsHelpers()
    {
        Assert.Equal(@"C:\F\bin\flameshot.exe", InstalledIconFinder.PickProgram([@"C:\F\Uninstall.exe", @"C:\F\bin\flameshot-cli.exe", @"C:\F\bin\flameshot.exe"], "Flameshot"));
        Assert.Null(InstalledIconFinder.PickProgram([@"C:\F\unins000.exe"], "Flameshot"));
    }

    [Fact]
    public void StoreLogo_IsFoundInItsRealSize()
    {
        string[] files = [@"C:\a\StoreLogo.scale-100.png", @"C:\a\StoreLogo.scale-200_contrast-black.png", @"C:\a\StoreLogo.scale-200.png", @"C:\a\StoreLogoBig.png"];
        Assert.Equal(files[2], InstalledIconFinder.PickLogo(files, "StoreLogo.png"));
        Assert.Null(InstalledIconFinder.PickLogo(files, "Other.png"));
    }
}
