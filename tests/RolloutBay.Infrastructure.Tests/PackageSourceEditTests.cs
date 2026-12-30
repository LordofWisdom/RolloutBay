using RolloutBay.Application.Catalog;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class PackageSourceEditTests
{
    private static readonly PackageSource Old = new()
    {
        RelativePath = "app.exe",
        OfficialDownloadUrl = "https://old.example/app.exe",
        WingetId = "Old.App",
        WingetScopeUndeclared = true,
        Sha256 = new string('a', 64),
        ExpectedPublisher = "Old Vendor",
        Origin = PackageOrigin.OnlineWinGet,
        LastKnownETag = "etag"
    };

    private static readonly PackageSourceEdit Unchanged = new(
        Old.RelativePath, "", Old.OfficialDownloadUrl!, Old.WingetId!, Old.Sha256!, Old.ExpectedPublisher!, true, UpdatePolicy.AskBeforeDownload);

    [Fact]
    public void UnchangedFields_KeepEverything()
    {
        var source = Unchanged.Apply(Old, PackageOrigin.ManualLocal);

        Assert.Equal(("Old Vendor", Old.Sha256, "etag", true, PackageOrigin.OnlineWinGet),
            (source.ExpectedPublisher, source.Sha256, source.LastKnownETag, source.WingetScopeUndeclared, source.Origin));
    }

    [Fact]
    public void AnotherVendor_CanBeEntered_AndEmptiedFieldsAreRemoved()
    {
        var source = (Unchanged with { DownloadUrl = " https://new.example/app.exe ", Publisher = " New Vendor ", Sha256 = " ", WingetId = "New.App" })
            .Apply(Old, PackageOrigin.ManualLocal);

        Assert.Equal("New Vendor", source.ExpectedPublisher);
        Assert.Null(source.Sha256);
        Assert.Null((Unchanged with { Publisher = "" }).Apply(Old, PackageOrigin.ManualLocal).ExpectedPublisher);
        // These belong to the old address and the old WinGet entry.
        Assert.Null(source.LastKnownETag);
        Assert.False(source.WingetScopeUndeclared);
    }

    [Fact]
    public void NewPackageWithoutAddress_IsOfflineOnly_AndNeverCheckedOnline()
    {
        var source = new PackageSourceEdit("setup.exe", @" D:\files ", "", "", "", "", false, UpdatePolicy.AskBeforeDownload).Apply(null, PackageOrigin.ManualLocal);

        Assert.Equal((true, false, UpdatePolicy.ManualOnly, @"D:\files", PackageOrigin.ManualLocal),
            (source.OfflineSupported, source.OnlineSupported, source.UpdatePolicy, source.CustomSourceDirectory, source.Origin));
    }
}
