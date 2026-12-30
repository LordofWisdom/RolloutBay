namespace RolloutBay.Infrastructure.Sources;

/// <summary>Which web site's icon stands for a package.</summary>
public static class IconDomains
{
    private static readonly string[] SharedHosts = ["github.com", "githubusercontent.com", "gitlab.com", "sourceforge.net", "amazonaws.com", "windows.net", "azureedge.net", "cloudfront.net"];

    /// <summary>The host of the download address, or null when many vendors publish there and its icon would be misleading.</summary>
    public static string? FromDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return null;

        var host = uri.Host.ToLowerInvariant();
        return SharedHosts.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal)) ? null : host;
    }
}
