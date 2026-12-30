using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Catalog;

/// <summary>What the person typed into the source fields of the software editor.</summary>
public sealed record PackageSourceEdit(
    string RelativePath,
    string CustomFolder,
    string DownloadUrl,
    string WingetId,
    string Sha256,
    string Publisher,
    bool AllowOnlineUpdateCheck,
    UpdatePolicy UpdatePolicy)
{
    /// <summary>An emptied field removes the old value: a file of another vendor would otherwise be refused for ever.</summary>
    public PackageSource Apply(PackageSource? previous, PackageOrigin originOfNew)
    {
        var url = NullIfEmpty(DownloadUrl);
        var wingetId = NullIfEmpty(WingetId);
        var isSameUrl = string.Equals(previous?.OfficialDownloadUrl, url, StringComparison.Ordinal);
        return new PackageSource
        {
            RelativePath = RelativePath.Trim(),
            CustomSourceDirectory = NullIfEmpty(CustomFolder),
            OfficialDownloadUrl = url,
            WingetId = wingetId,
            WingetScopeUndeclared = previous is { WingetScopeUndeclared: true }
                && string.Equals(previous.WingetId, wingetId, StringComparison.OrdinalIgnoreCase),
            Sha256 = NullIfEmpty(Sha256)?.ToLowerInvariant(),
            ExpectedPublisher = NullIfEmpty(Publisher),
            OfflineSupported = !string.IsNullOrWhiteSpace(RelativePath),
            OnlineSupported = url is not null || wingetId is not null,
            Origin = previous?.Origin ?? originOfNew,
            AllowOnlineUpdateCheck = AllowOnlineUpdateCheck,
            UpdatePolicy = AllowOnlineUpdateCheck ? UpdatePolicy : UpdatePolicy.ManualOnly,
            LastKnownETag = isSameUrl ? previous?.LastKnownETag : null,
            LastCheckedUtc = isSameUrl ? previous?.LastCheckedUtc : null
        };
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
