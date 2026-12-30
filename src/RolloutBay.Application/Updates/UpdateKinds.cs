using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Updates;

/// <summary>Sorts updates into the groups of the screen.</summary>
public static class UpdateKinds
{
    public const string Games = "Oyun";
    public const string Other = "Diğer";

    /// <summary>Words that publishers use as tags in WinGet, for apps that are not in the built-in catalog. The first match counts.</summary>
    private static readonly (string Kind, string[] Tags)[] ByTag =
    [
        (Games, ["game", "games", "gaming", "game-launcher", "game-store", "videogames", "video-games"]),
        ("Tarayıcılar", ["browser", "web-browser"]),
        ("Güvenlik & Şifre Yönetimi", ["password", "password-manager", "antivirus", "encryption", "vpn-client"]),
        ("Sistem Bileşenleri", ["runtime", ".net", "dotnet", "redistributable", "driver", "framework", "windowssdk", "sdk"]),
        ("Geliştirme & Veri", ["developer-tools", "development", "programming", "ide", "cli", "git", "database", "ai", "llm", "code-editor", "coding"]),
        ("İletişim & Toplantı", ["chat", "voip", "voice", "email", "mail", "messaging", "meeting", "voice-chat"]),
        ("Medya & Ekran Görüntüsü", ["video", "audio", "music", "media", "screenshot", "screen-capture", "video-editor", "player"]),
        ("CAD, Tasarım & Mühendislik", ["cad", "3d", "design", "autodesk", "bim"]),
        ("Belge, PDF & Tarayıcı", ["pdf", "ebook", "document"]),
        ("Ağ, VPN & Uzak Bağlantı", ["network", "vpn", "remote-desktop", "remote-access", "ssh"]),
        ("Ofis & Üretkenlik", ["office", "notes", "note-taking", "productivity", "calendar"]),
        ("Yardımcı Araçlar", ["utility", "utilities", "tool", "tools", "search"])
    ];

    public static string FromTags(IReadOnlyList<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        return ByTag.FirstOrDefault(k => tags.Any(t => k.Tags.Contains(t.Trim().Replace(' ', '-'), StringComparer.OrdinalIgnoreCase))).Kind ?? Other;
    }

    /// <summary>By importance, most urgent first. Without an answer yet an update is in the last group.</summary>
    public static IReadOnlyList<IGrouping<UpdateImportance, T>> ByImportance<T>(IEnumerable<T> updates, Func<T, UpdateInsight?> insight) =>
        updates.GroupBy(u => insight(u)?.Importance ?? UpdateImportance.Unknown).OrderBy(g => g.Key).ToList();

    /// <summary>By kind of app; the group for everything else comes last.</summary>
    public static IReadOnlyList<IGrouping<string, T>> ByKind<T>(IEnumerable<T> updates, Func<T, string> kind, StringComparer comparer) =>
        updates.GroupBy(kind).OrderBy(g => g.Key == Other).ThenBy(g => g.Key, comparer).ToList();
}
