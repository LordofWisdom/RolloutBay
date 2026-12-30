using System.Text.Json;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Infrastructure.Sources;

public sealed record LiveWinGetPackageDetails(
    string WingetId,
    string? Publisher,
    string? Description,
    string? License,
    string? Pricing,
    string? HomepageUrl,
    string? InstallerType,
    string? InstallerUrl);

public sealed record OnlineCatalogEntry(
    string WingetId,
    string DisplayName,
    string Vendor,
    string Version,
    string Category,
    string? OfficialDownloadUrl,
    string SourceLabel,
    IReadOnlyDictionary<string, string>? LocalizedDownloadUrls = null,
    string? LanguageSupportLabel = null,
    string? DetectionDisplayName = null,
    IReadOnlyList<string>? RecommendedSilentArgs = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? LocalizedSilentArgs = null,
    string? PricingTier = null,
    string? LicenseType = null,
    string? Summary = null,
    string? ShortLicense = null,
    string? IconDomain = null,
    string? BrandColor = null,
    string? HomepageUrl = null,
    string? WingetSource = null,
    string? InstallScope = null,
    string? ExpectedPublisher = null,
    string? AppxPackageFamily = null)
{
    /// <summary>Values of <see cref="InstallScope"/>. A missing value means machine-wide.</summary>
    public const string UserScope = "user";
    public const string UndeclaredScope = "undeclared";

    public bool SupportsExplicitLanguageChoice =>
        (LocalizedDownloadUrls is { Count: > 1 })
        || (LocalizedSilentArgs is { Count: > 1 });

    public bool IsMicrosoftStorePackage =>
        string.Equals(WingetSource, "msstore", StringComparison.OrdinalIgnoreCase)
        || WinGetInstallerAdapter.IsMicrosoftStoreId(WingetId);

    public string LanguageDisplay => string.IsNullOrWhiteSpace(LanguageSupportLabel)
        ? "Çok Dilli (Sistem Dili)"
        : LanguageSupportLabel;

    public string PricingDisplay => string.IsNullOrWhiteSpace(PricingTier)
        ? "Ücretsiz"
        : PricingTier;

    public string LicenseDisplay => string.IsNullOrWhiteSpace(LicenseType)
        ? "Ücretsiz / Standart"
        : LicenseType;

    public string ShortLicenseDisplay
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ShortLicense))
            {
                return ShortLicense;
            }

            var raw = LicenseDisplay;
            if (raw.Length <= 16) return raw;
            var slashIdx = raw.IndexOf('/', StringComparison.Ordinal);
            if (slashIdx > 2 && slashIdx <= 16) return raw[..slashIdx].Trim();
            var parenIdx = raw.IndexOf('(', StringComparison.Ordinal);
            if (parenIdx > 2 && parenIdx <= 16) return raw[..parenIdx].Trim();
            return raw[..15].TrimEnd() + "…";
        }
    }

    public string SummaryDisplay => string.IsNullOrWhiteSpace(Summary)
        ? $"{Vendor} — {Category}"
        : Summary;

    public string BrandColorHex =>
        !string.IsNullOrWhiteSpace(BrandColor) && BrandColor.StartsWith('#') && (BrandColor.Length == 7 || BrandColor.Length == 9)
            ? BrandColor
            : "#2563EB";

    public string? EffectiveIconDomain
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(IconDomain)) return IconDomain.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(HomepageUrl) && Uri.TryCreate(HomepageUrl, UriKind.Absolute, out var homeUri))
            {
                var host = homeUri.Host.ToLowerInvariant();
                return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
            }

            return IconDomains.FromDownloadUrl(OfficialDownloadUrl);
        }
    }

    public string? ResolveDownloadUrl(string? preferredCulture)
    {
        if (LocalizedDownloadUrls is { Count: > 0 } && !string.IsNullOrWhiteSpace(preferredCulture))
        {
            if (LocalizedDownloadUrls.TryGetValue(preferredCulture, out var exact))
            {
                return exact;
            }

            var prefix = preferredCulture.Split('-')[0];
            var match = LocalizedDownloadUrls.FirstOrDefault(kv =>
                kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(match.Value))
            {
                return match.Value;
            }
        }

        return OfficialDownloadUrl;
    }

    public IReadOnlyList<string> ResolveSilentArgs(string? preferredCulture)
    {
        if (LocalizedSilentArgs is { Count: > 0 } && !string.IsNullOrWhiteSpace(preferredCulture))
        {
            if (LocalizedSilentArgs.TryGetValue(preferredCulture, out var exact) && exact.Count > 0)
            {
                return exact;
            }

            var prefix = preferredCulture.Split('-')[0];
            var match = LocalizedSilentArgs.FirstOrDefault(kv =>
                kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (match.Value is { Count: > 0 })
            {
                return match.Value;
            }
        }

        return RecommendedSilentArgs is { Count: > 0 } ? RecommendedSilentArgs : [];
    }
}

internal sealed class OnlineCatalogDocument
{
    public IReadOnlyList<OnlineCatalogEntry> Entries { get; init; } = [];
}

/// <summary>
/// Loads the verified Microsoft WinGet official enterprise & office software catalog
/// from <c>catalog/online-office-catalog.json</c> (sorted alphabetically by category and name,
/// including pricing tier, license type, localized installers/silent flags, and wildcard detection)
/// and supports live, injection-safe <c>winget search</c> queries across 6,000+ packages.
/// </summary>
public sealed class WinGetCatalogSearchService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private const string CommunitySource = "winget";
    private const string StoreSource = "msstore";

    private readonly IProcessRunner _processRunner;

    /// <summary>The copy that only Windows can change; the name alone would also find a file that another program put on the PATH.</summary>
    private readonly Lazy<string> _winget;

    public WinGetCatalogSearchService(IProcessRunner? processRunner = null, string? wingetExecutable = null)
    {
        _processRunner = processRunner ?? new ProcessJobRunner();
        _winget = new Lazy<string>(() => wingetExecutable ?? WinGetLocator.FindProtectedExecutable() ?? "winget.exe");
    }

    public static IReadOnlyList<OnlineCatalogEntry> LoadVerifiedOfficeDatabase(string? jsonFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(jsonFilePath) && File.Exists(jsonFilePath))
        {
            try
            {
                var json = File.ReadAllText(jsonFilePath);
                var doc = JsonSerializer.Deserialize<OnlineCatalogDocument>(json, JsonOptions);
                if (doc?.Entries is { Count: > 0 })
                {
                    return SortAlphabetically(doc.Entries);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Fall back to built-in verified baseline below.
            }
        }

        return SortAlphabetically(GetCuratedOfficeDatabase());
    }

    private static readonly StringComparer TurkishComparer =
        StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("tr-TR"), ignoreCase: true);

    public static IReadOnlyList<OnlineCatalogEntry> SortAlphabetically(IEnumerable<OnlineCatalogEntry> entries) =>
        entries
            .OrderBy(e => e.Category, TurkishComparer)
            .ThenBy(e => e.DisplayName, TurkishComparer)
            .ToList();

    public static IReadOnlyList<OnlineCatalogEntry> GetCuratedOfficeDatabase() =>
    [
        new("AnyDesk.AnyDesk", "AnyDesk", "AnyDesk Software GmbH", "9.0", "Ağ, VPN & Uzak Bağlantı", "https://download.anydesk.com/AnyDesk.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "AnyDesk*", ["--install", @"C:\Program Files (x86)\AnyDesk", "--start-with-win", "--silent"], null, "Freemium", "Freemium / Kurumsal Lisans", "Hızlı uzak masaüstü desteği ve kurumsal teknik yardım aracı.", ExpectedPublisher: "AnyDesk Software GmbH"),
        new("Fortinet.FortiClientVPN", "FortiClient VPN", "Fortinet", "7.4", "Ağ, VPN & Uzak Bağlantı", "https://filestore.fortinet.com/forticlient/downloads/FortiClientVPNOnlineInstaller.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "FortiClient*", ["/quiet", "/norestart"], null, "Ücretsiz", "Ücretsiz Kurumsal (Freeware)", "Kurumsal SSL ve IPsec VPN bağlantısı istemcisi.", ExpectedPublisher: "Fortinet Technologies (Canada) ULC"),
        new("OpenVPNTechnologies.OpenVPNConnect", "OpenVPN Connect (x64 MSI)", "OpenVPN Inc.", "3.9.1", "Ağ, VPN & Uzak Bağlantı", "https://openvpn.net/downloads/openvpn-connect-v3-windows.msi", "Resmi MSI + WinGet", null, "İngilizce (Standart)", "OpenVPN Connect*", ["/qn", "/norestart"], null, "Ücretsiz", "Ücretsiz (Freeware)", "Resmi kurumsal OpenVPN bağlantı istemcisi.", ExpectedPublisher: "OpenVPN Inc."),
        new("PuTTY.PuTTY", "PuTTY (x64 MSI)", "Simon Tatham", "0.85.0", "Ağ, VPN & Uzak Bağlantı", "https://the.earth.li/~sgtatham/putty/0.85/w64/putty-64bit-0.85-installer.msi", "Resmi MSI + WinGet", null, "İngilizce (Standart)", "PuTTY*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MIT", "Sunucu ve ağ cihazları için hafif SSH / Telnet istemcisi.", ExpectedPublisher: "Simon Tatham"),
        new("Tailscale.Tailscale", "Tailscale VPN (x64 MSI)", "Tailscale Inc.", "1.106.6", "Ağ, VPN & Uzak Bağlantı", "https://pkgs.tailscale.com/stable/tailscale-setup-latest-amd64.msi", "Resmi MSI + WinGet", null, "İngilizce (Standart)", "Tailscale*", ["/qn", "/norestart"], null, "Freemium", "BSD-3-Clause / Kurumsal Plan", "WireGuard tabanlı kurumsal Zero Trust VPN.", ExpectedPublisher: "Tailscale Inc."),
        new("TeamViewer.TeamViewer", "TeamViewer (x64)", "TeamViewer", "15.x", "Ağ, VPN & Uzak Bağlantı", "https://download.teamviewer.com/download/TeamViewer_Setup_x64.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "TeamViewer*", ["/S"], null, "Freemium", "Ticari (Kurumsal Lisans Gerekli)", "Kurumsal uzaktan erişim ve IT yardım masası aracı.", ExpectedPublisher: "TeamViewer Germany GmbH"),
        new("WireGuard.WireGuard", "WireGuard VPN", "WireGuard Team", "1.1.1", "Ağ, VPN & Uzak Bağlantı", "https://download.wireguard.com/windows-client/wireguard-installer.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "WireGuard*", ["/S"], null, "Ücretsiz (Açık Kaynak)", "GPL-2.0 / MIT", "Yüksek performanslı modern açık kaynak VPN tüneli.", ExpectedPublisher: "WireGuard LLC"),
        new("7zip.7zip", "7-Zip (x64 MSI)", "Igor Pavlov", "26.06", "Arşivleme & Dosya", "https://github.com/ip7z/7zip/releases/download/26.06/7z2606-x64.msi", "Resmi MSI + WinGet", null, "Çok Dilli (Sistem Dili)", "7-Zip*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "LGPL-2.1", "ZIP, RAR, 7z ve TAR arşivlerini açma/sıkıştırma aracı."),
        new("WinMerge.WinMerge", "WinMerge (x64)", "Thingamahoochie", "2.16.60.2", "Arşivleme & Dosya", "https://github.com/WinMerge/winmerge/releases/download/v2.16.60.2/WinMerge-2.16.60.2-x64-Setup.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Türkçe Dahil)", "WinMerge*", ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"], null, "Ücretsiz (Açık Kaynak)", "GPL-2.0", "Dosya ve klasör karşılaştırma ve birleştirme aracı.", ExpectedPublisher: "Takashi Sawanaka"),
        new("RARLab.WinRAR", "WinRAR (x64)", "win.rar GmbH", "7.30", "Arşivleme & Dosya", "https://www.win-rar.com/fileadmin/winrar-versions/winrar/winrar-x64-730tr.exe", "Resmi HTTPS + WinGet", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tr-TR"] = "https://www.win-rar.com/fileadmin/winrar-versions/winrar/winrar-x64-730tr.exe", ["en-US"] = "https://www.win-rar.com/fileadmin/winrar-versions/winrar/winrar-x64-730.exe" }, "Otomatik (Uygulama Diline Göre)", "WinRAR*", ["/S"], null, "Ücretli / Kurumsal Lisans", "Ticari / 40 Gün Deneme", "RAR ve ZIP arşiv yönetim yazılımı.", ExpectedPublisher: "win.rar GmbH"),
        new("Adobe.Acrobat.Reader.64-bit", "Adobe Acrobat Reader (64-bit MUI)", "Adobe", "26.003.22210", "Belge, PDF & Tarayıcı", "https://ardownload3.adobe.com/pub/adobe/acrobat/win/AcrobatDC/2600322210/AcroRdrDCx642600322210_MUI.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (MUI — Türkçe Dahil)", "Adobe Acrobat*", ["/sAll", "/rs", "/rps", "/msi", "EULA_ACCEPT=YES"], null, "Ücretsiz", "Ücretsiz Kurumsal (Freeware)", "Standart PDF görüntüleme ve e-imza doğrulama aracı.", ExpectedPublisher: "Adobe Inc."),
        new("Foxit.FoxitReader", "Foxit PDF Reader (x64)", "Foxit Software", "2026.2.2", "Belge, PDF & Tarayıcı", null, "Microsoft WinGet", null, "Çok Dilli (MUI)", "Foxit PDF Reader*", [], null, "Ücretsiz", "Ücretsiz (Freeware)", "Hızlı, hafif ve gelişmiş not alma destekli PDF okuyucu."),
        new("Cyanfish.NAPS2", "NAPS2 Belge Tarayıcı & OCR (x64 MSI)", "NAPS2", "8.6.1", "Belge, PDF & Tarayıcı", "https://github.com/cyanfish/naps2/releases/download/v8.6.1/naps2-8.6.1-win-x64.msi", "Resmi MSI + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "NAPS2*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "GPL-2.0", "Ofis tarayıcılarından tek tıkla PDF tarama ve Türkçe OCR.", ExpectedPublisher: "NAPS2 Software", AppxPackageFamily: "naps2software.naps2-notanotherpdfscanner_26wtbmt6bpx1m"),
        new("SumatraPDF.SumatraPDF", "SumatraPDF (x64)", "Krzysztof Kowalczyk", "3.6.1", "Belge, PDF & Tarayıcı", "https://www.sumatrapdfreader.org/dl/rel/3.6.1/SumatraPDF-3.6.1-64-install.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "SumatraPDF*", ["-s", "-all-users"], null, "Ücretsiz (Açık Kaynak)", "GPL-3.0", "Anında açılan ultra hafif PDF, ePub ve XPS okuyucu.", ExpectedPublisher: "Krzysztof Kowalczyk"),
        new("Dropbox.Dropbox", "Dropbox Masaüstü", "Dropbox Inc.", "283.4", "Bulut & Yedekleme", "https://www.dropbox.com/download?plat=win&full=1", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "Dropbox*", ["/S"], null, "Freemium", "Freemium / Kurumsal Abonelik", "Bulut dosya eşitleme ve ekip paylaşım istemcisi.", ExpectedPublisher: "Dropbox, Inc"),
        new("Google.GoogleDrive", "Google Drive Masaüstü", "Google LLC", "Latest", "Bulut & Yedekleme", "https://dl.google.com/drive-file-stream/GoogleDriveSetup.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "Google Drive*", ["--silent", "--desktop_shortcut"], null, "Freemium", "Freemium / Google Workspace", "Google Workspace ve Drive dosyalarına yerel erişim.", ExpectedPublisher: "Google LLC"),
        new("Microsoft.OneDrive", "Microsoft OneDrive", "Microsoft Corporation", "Latest", "Bulut & Yedekleme", "https://go.microsoft.com/fwlink/?linkid=844652", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "Microsoft OneDrive*", ["/silent", "/allusers"], null, "Freemium", "Microsoft 365 / Ücretsiz Temel", "Microsoft 365 ve SharePoint kurumsal dosya senkronizasyonu.", ExpectedPublisher: "Microsoft Corporation"),
        new("DBeaver.DBeaver.Community", "DBeaver Community (x64)", "DBeaver Corp", "Latest", "Geliştirme & Veri", "https://dbeaver.io/files/dbeaver-ce-latest-x86_64-setup.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "DBeaver*", ["/S", "/allusers"], null, "Ücretsiz (Açık Kaynak)", "Apache-2.0", "Evrensel SQL veritabanı yönetim aracı.", ExpectedPublisher: "DBeaver Corp"),
        new("Git.Git", "Git for Windows (x64)", "Git Project", "2.56.1.2", "Geliştirme & Veri", "https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.2/Git-2.56.1.2-64-bit.exe", "Resmi HTTPS + WinGet", null, "İngilizce (Standart)", "Git", ["/VERYSILENT", "/NORESTART", "/NOCANCEL"], null, "Ücretsiz (Açık Kaynak)", "GPL-2.0", "Dağıtık sürüm kontrol sistemi ve Git Bash kabuğu.", ExpectedPublisher: "Johannes Schindelin"),
        new("Microsoft.AzureCLI", "Microsoft Azure CLI (x64 MSI)", "Microsoft Corporation", "2.94.1", "Geliştirme & Veri", "https://aka.ms/installazurecliwindowsx64", "Resmi MSI + WinGet", null, "İngilizce (Standart)", "Microsoft Azure CLI*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MIT", "Azure ve Entra ID kaynakları için resmi komut satırı aracı.", ExpectedPublisher: "Microsoft Corporation"),
        new("Microsoft.PowerBI", "Microsoft Power BI Desktop (x64)", "Microsoft Corporation", "Latest", "Geliştirme & Veri", "https://download.microsoft.com/download/8/8/0/880BCA75-79DD-466A-927D-1ABF1F5454B0/PBIDesktopSetup_x64.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Microsoft Power*BI Desktop*", ["-quiet", "-norestart", "ACCEPT_EULA=1"], null, "Ücretsiz", "Ücretsiz Masaüstü (Pro Paylaşım Lisanslı)", "Finans ve yönetim ekipleri için iş zekası raporlama aracı.", ExpectedPublisher: "Microsoft Corporation"),
        new("Microsoft.PowerShell", "Microsoft PowerShell 7 (x64 MSI)", "Microsoft Corporation", "7.6.11", "Geliştirme & Veri", "https://github.com/PowerShell/PowerShell/releases/download/v7.6.11/PowerShell-7.6.11-win-x64.msi", "Resmi MSI + WinGet", null, "İngilizce (Standart)", "PowerShell 7*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MIT", "Modern çapraz platform IT otomasyon kabuğu.", ExpectedPublisher: "Microsoft Corporation", AppxPackageFamily: "Microsoft.PowerShell_8wekyb3d8bbwe"),
        new("OpenJS.NodeJS.LTS", "Node.js 22 LTS (x64 MSI)", "OpenJS Foundation", "26.15.1", "Geliştirme & Veri", "https://nodejs.org/dist/v26.15.1/node-v26.15.1-x64.msi", "Resmi MSI + WinGet", null, "İngilizce (Standart)", "Node.js*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MIT", "Uzun süreli destekli JavaScript çalışma zamanı.", ExpectedPublisher: "OpenJS Foundation"),
        new("Notepad++.Notepad++", "Notepad++ (x64 MSI)", "Notepad++ Team", "8.9.9.1", "Geliştirme & Veri", "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.9.9.1/npp.8.9.9.1.Installer.x64.msi", "Resmi MSI + WinGet", null, "Çok Dilli (Sistem Dili)", "Notepad++*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "GPL-3.0", "Hızlı metin, XML, JSON, CSV ve kaynak kod düzenleyicisi.", ExpectedPublisher: "NOTEPAD++"),
        new("Postman.Postman", "Postman (x64)", "Postman Inc.", "Latest", "Geliştirme & Veri", "https://dl.pstmn.io/download/latest/win64", "Resmi HTTPS + WinGet", null, "İngilizce (Standart)", "Postman*", ["-s"], null, "Freemium", "Freemium / Ekip Aboneliği", "REST ve GraphQL API test platformu.", InstallScope: OnlineCatalogEntry.UserScope, ExpectedPublisher: "Postman, Inc."),
        new("Python.Python.3.13", "Python 3.13 (x64)", "Python Software Foundation", "3.13.17", "Geliştirme & Veri", "https://www.python.org/ftp/python/3.13.17/python-3.13.17-amd64.exe", "Resmi HTTPS + WinGet", null, "İngilizce (Standart)", "Python 3.13*", ["/quiet", "InstallAllUsers=1", "PrependPath=1"], null, "Ücretsiz (Açık Kaynak)", "PSF-2.0", "Veri analizi ve otomasyon için Python 3.13.", ExpectedPublisher: "Python Software Foundation"),
        new("Microsoft.SQLServerManagementStudio", "SQL Server Management Studio (SSMS)", "Microsoft Corporation", "Latest", "Geliştirme & Veri", "https://aka.ms/ssmsfullsetup", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "Microsoft SQL Server Management Studio*", ["/install", "/quiet", "/norestart"], null, "Ücretsiz", "Ücretsiz Kurumsal (Microsoft)", "Microsoft SQL Server ve Azure SQL yönetim ortamı.", ExpectedPublisher: "Microsoft Corporation"),
        new("SublimeHQ.SublimeText.4", "Sublime Text 4 (x64)", "Sublime HQ", "4215", "Geliştirme & Veri", "https://download.sublimetext.com/sublime_text_build_4215_x64_setup.exe", "Resmi HTTPS + WinGet", null, "İngilizce (Standart)", "Sublime Text*", ["/VERYSILENT", "/NORESTART"], null, "Ücretli / Kurumsal Lisans", "Ticari (Değerlendirme Sürümü)", "Ultra hızlı metin ve kod editörü.", ExpectedPublisher: "Sublime HQ Pty Ltd"),
        new("Microsoft.VisualStudioCode", "Visual Studio Code (x64)", "Microsoft Corporation", "Latest", "Geliştirme & Veri", "https://code.visualstudio.com/sha/download?build=stable&os=win32-x64", "Resmi HTTPS + WinGet", null, "Çok Dilli (Türkçe Paket Destekli)", "Microsoft Visual Studio Code*", ["/VERYSILENT", "/NORESTART", "/MERGETASKS=!runcode,addcontextmenufiles,addcontextmenufolders,addtopath"], null, "Ücretsiz", "MIT / Microsoft Ürün Lisansı", "Modern yazılım geliştirme ve kod editörü.", ExpectedPublisher: "Microsoft Corporation"),
        new("Bitwarden.Bitwarden", "Bitwarden Şifre Yöneticisi", "Bitwarden Inc.", "Latest", "Güvenlik & Şifre Yönetimi", "https://vault.bitwarden.com/download/?app=desktop&platform=windows", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Bitwarden*", ["/S", "/allusers"], null, "Freemium", "GPL-3.0 / Kurumsal Plan", "Uçtan uca şifreli kurumsal ve bireysel parola kasası.", ExpectedPublisher: "Bitwarden Inc.", AppxPackageFamily: "8bitsolutionsllc.bitwardendesktop_jhp7wx9v9pf64"),
        new("KeePassXCTeam.KeePassXC", "KeePassXC (x64 MSI)", "KeePassXC Team", "2.8.0", "Güvenlik & Şifre Yönetimi", "https://github.com/keepassxreboot/keepassxc/releases/download/2.8.0/KeePassXC-2.8.0-x64.msi", "Resmi MSI + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "KeePassXC*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "GPL-3.0", "Çevrimdışı yerel şifreli parola kasası.", ExpectedPublisher: "DroidMonkey Apps, LLC"),
        new("Discord.Discord", "Discord", "Discord Inc.", "Latest", "İletişim & Toplantı", "https://discord.com/api/downloads/distributions/app/installers/latest?channel=stable&platform=win&arch=x64", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Discord*", ["-s"], null, "Freemium", "Freemium (Ücretsiz Temel)", "Sesli, görüntülü ve kanallı ekip iletişim platformu.", InstallScope: OnlineCatalogEntry.UserScope, ExpectedPublisher: "Discord Inc."),
        new("Microsoft.Teams", "Microsoft Teams (x64 MSIX)", "Microsoft Corporation", "26334.1708", "İletişim & Toplantı", "https://teamsinstaller.public.onecdn.static.microsoft/production-windows-x64/26334.1708.5530.6563/MSTeams-x64.msix", "Resmi MSIX + WinGet", null, "Çok Dilli (Sistem Dili)", "MSTeams*", [], null, "Freemium", "Microsoft 365 / Ücretsiz Temel", "Kurumsal sohbet, görüntülü toplantı ve iş birliği.", ExpectedPublisher: "Microsoft Corporation", AppxPackageFamily: "MSTeams_8wekyb3d8bbwe"),
        new("Mozilla.Thunderbird.ESR", "Mozilla Thunderbird ESR (x64 MSI)", "MZLA Technologies", "153.9.0", "İletişim & Toplantı", "https://download-installer.cdn.mozilla.net/pub/thunderbird/releases/153.9.0esr/win64/tr/Thunderbird%20Setup%20153.9.0esr.msi", "Resmi MSI + WinGet", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tr-TR"] = "https://download-installer.cdn.mozilla.net/pub/thunderbird/releases/153.9.0esr/win64/tr/Thunderbird%20Setup%20153.9.0esr.msi", ["en-US"] = "https://download-installer.cdn.mozilla.net/pub/thunderbird/releases/153.9.0esr/win64/en-US/Thunderbird%20Setup%20153.9.0esr.msi" }, "Otomatik (Uygulama Diline Göre)", "Mozilla Thunderbird*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MPL-2.0", "Uzun süreli destekli kurumsal e-posta ve takvim istemcisi.", ExpectedPublisher: "Mozilla Corporation"),
        new("SlackTechnologies.Slack", "Slack (x64)", "Salesforce / Slack", "4.53.304", "İletişim & Toplantı", "https://downloads.slack-edge.com/desktop-releases/windows/x64/4.53.304/SlackSetup.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "Slack*", ["-s"], null, "Freemium", "Freemium / Kurumsal Abonelik", "Departman kanallarıyla kurumsal mesajlaşma.", ExpectedPublisher: "Slack Technologies, LLC", AppxPackageFamily: "com.tinyspeck.slackdesktop_8yrtsj140pw4g"),
        new("Telegram.TelegramDesktop", "Telegram Desktop (x64)", "Telegram FZ-LLC", "7.5.3", "İletişim & Toplantı", "https://telegram.org/dl/desktop/win64", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Telegram Desktop*", ["/VERYSILENT", "/NORESTART"], null, "Ücretsiz", "GPL-3.0 (İstemci)", "Hızlı masaüstü anlık mesajlaşma istemcisi.", ExpectedPublisher: "Telegram FZ-LLC"),
        new("Zoom.Zoom", "Zoom Workplace (x64 MSI)", "Zoom Communications", "7.3", "İletişim & Toplantı", "https://zoom.us/client/latest/ZoomInstallerFull.msi?archType=x64", "Resmi MSI + WinGet", null, "Çok Dilli (Sistem Dili)", "Zoom*", ["/qn", "/norestart"], null, "Freemium", "Freemium / Kurumsal Lisans", "Video konferans, webinar ve çevrimiçi toplantı.", ExpectedPublisher: "Zoom Communications, Inc."),
        new("Audacity.Audacity", "Audacity (x64)", "Muse Group / Audacity", "4.0.2", "Medya & Ekran Görüntüsü", "https://github.com/audacity/audacity/releases/download/Audacity-4.0.2/audacity-win-4.0.2-x86_64.msi", "Resmi MSI + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Audacity*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "GPL-3.0", "Ses kaydı ve düzenleme yazılımı.", InstallScope: OnlineCatalogEntry.UndeclaredScope, ExpectedPublisher: "MUSECY SM LTD"),
        new("Greenshot.Greenshot", "Greenshot", "Greenshot Team", "1.3.328", "Medya & Ekran Görüntüsü", "https://github.com/greenshot/greenshot/releases/download/v1.3.328/Greenshot-INSTALLER-1.3.328-RELEASE.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Greenshot*", ["/VERYSILENT", "/NORESTART"], null, "Ücretsiz (Açık Kaynak)", "GPL-3.0", "Ofis dokümantasyonu için hızlı ekran görüntüsü ve işaretleme.", ExpectedPublisher: "Thomas Braun"),
        new("HandBrake.HandBrake", "HandBrake (x64)", "HandBrake Team", "1.12.0", "Medya & Ekran Görüntüsü", "https://github.com/HandBrake/HandBrake/releases/download/1.12.0/HandBrake-1.12.0-x86_64-Win_GUI.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Türkçe Dahil)", "HandBrake*", ["/S"], null, "Ücretsiz (Açık Kaynak)", "GPL-2.0", "Eğitim ve sunum videoları için açık kaynak video dönüştürücü.", ExpectedPublisher: "Open Source Developer Scott Rae"),
        new("ShareX.ShareX", "ShareX", "ShareX Team", "22.5.0", "Medya & Ekran Görüntüsü", "https://github.com/ShareX/ShareX/releases/download/v22.5.0/ShareX-22.5.0-setup-x64.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "ShareX*", ["/VERYSILENT", "/NORESTART"], null, "Ücretsiz (Açık Kaynak)", "GPL-3.0", "Ekran görüntüsü, GIF/video kaydı ve OCR yakalama aracı."),
        new("TheDocumentFoundation.LibreOffice", "LibreOffice (x64 MSI)", "The Document Foundation", "26.8.3.1", "Ofis & Üretkenlik", "https://downloadarchive.documentfoundation.org/libreoffice/old/26.8.3.1/win/x86_64/LibreOffice_26.8.3.1_Win_x86-64.msi", "Resmi MSI + WinGet", null, "Otomatik (Uygulama Diline Göre)", "LibreOffice*", ["/qn", "/norestart", "ADDLOCAL=ALL", "UI_LANGS=tr,en_US", "REBOOTYESNO=No", "REGISTER_ALL_MSO_TYPES=0"], new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { ["tr-TR"] = ["/qn", "/norestart", "ADDLOCAL=ALL", "UI_LANGS=tr,en_US", "REBOOTYESNO=No", "REGISTER_ALL_MSO_TYPES=0"], ["en-US"] = ["/qn", "/norestart", "ADDLOCAL=ALL", "UI_LANGS=en_US", "REBOOTYESNO=No", "REGISTER_ALL_MSO_TYPES=0"] }, "Ücretsiz (Açık Kaynak)", "MPL-2.0", "Tam kapsamlı ücretsiz ofis paketi (Writer, Calc, Impress).", ExpectedPublisher: "The Document Foundation"),
        new("Microsoft.Office", "Microsoft 365 / Office", "Microsoft Corporation", "16.0", "Ofis & Üretkenlik", null, "Microsoft WinGet", null, "Çok Dilli (ODT / WinGet)", "Microsoft 365*|Kurumlar için Microsoft 365*", [], null, "Ücretli / Kurumsal Lisans", "Ticari (Microsoft 365 Abonelik)", "Word, Excel, PowerPoint ve Outlook kurumsal ofis paketi."),
        new("Notion.Notion", "Notion", "Notion Labs Inc.", "7.48.0", "Ofis & Üretkenlik", "https://www.notion.so/desktop/windows/download", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "Notion*", ["/S"], null, "Freemium", "Freemium / Kurumsal Çalışma Alanı", "Kurumsal bilgi bankası ve proje çalışma alanı.", ExpectedPublisher: "Notion Labs, Inc.", AppxPackageFamily: "com.notion.app.desktop.notion_87smfmv0eebam"),
        new("Obsidian.Obsidian", "Obsidian", "Dynalist Inc.", "1.15.1", "Ofis & Üretkenlik", "https://github.com/obsidianmd/obsidian-releases/releases/download/v1.15.1/Obsidian-1.15.1.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Obsidian*", ["/S"], null, "Freemium", "Ücretsiz (Ticari Lisans Opsiyonel)", "Yerel Markdown tabanlı hızlı bilgi tabanı.", ExpectedPublisher: "Dynalist Inc"),
        new("ONLYOFFICE.DesktopEditors", "ONLYOFFICE Desktop Editors (x64 MSI)", "Ascensio System SIA", "Latest", "Ofis & Üretkenlik", "https://download.onlyoffice.com/install/desktop/editors/windows/distrib/onlyoffice/DesktopEditors_x64.msi", "Resmi MSI + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "ONLYOFFICE*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "AGPL-3.0", "Yüksek DOCX/XLSX uyumlu modern ücretsiz ofis paketi.", ExpectedPublisher: "Ascensio System SIA"),
        new("Microsoft.DotNet.DesktopRuntime.10", ".NET 10 Desktop Runtime (x64)", "Microsoft Corporation", "10.0.16", "Sistem Bileşenleri", "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe", "Resmi HTTPS + WinGet", null, "Dil Bağımsız (Sistem)", "Microsoft Windows Desktop Runtime* 10.0.*(x64)*", ["/install", "/quiet", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MIT", "Modern .NET 10 masaüstü uygulamaları çalışma zamanı.", ExpectedPublisher: "Microsoft Corporation"),
        new("Microsoft.DotNet.DesktopRuntime.8", ".NET 8 Desktop Runtime LTS (x64)", "Microsoft Corporation", "8.0.34", "Sistem Bileşenleri", "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe", "Resmi HTTPS + WinGet", null, "Dil Bağımsız (Sistem)", "Microsoft Windows Desktop Runtime - 8.0*(x64)*", ["/install", "/quiet", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MIT", "Kurumsal muhasebe/ERP uygulamaları için .NET 8 LTS.", ExpectedPublisher: "Microsoft Corporation"),
        new("Microsoft.OpenJDK.21", "Microsoft OpenJDK 21 LTS (x64 MSI)", "Microsoft Corporation", "21.0.13", "Sistem Bileşenleri", "https://aka.ms/download-jdk/microsoft-jdk-21-windows-x64.msi", "Resmi MSI + WinGet", null, "Dil Bağımsız (Sistem)", "Microsoft Build of OpenJDK* 21.0.*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "GPL-2.0 CPE", "E-İmza, UYAP ve Java kurumsal uygulamaları için OpenJDK 21 LTS.", ExpectedPublisher: "Microsoft Corporation"),
        new("Microsoft.VCRedist.2015+.x64", "Visual C++ 2015-2022 Redistributable (x64)", "Microsoft Corporation", "14.52", "Sistem Bileşenleri", "https://aka.ms/vs/17/release/vc_redist.x64.exe", "Resmi HTTPS + WinGet", null, "Dil Bağımsız (Sistem)", "Microsoft Visual C++ * Redistributable (x64) - 14.*", ["/install", "/quiet", "/norestart"], null, "Ücretsiz", "Ücretsiz Sistem Bileşeni (Microsoft)", "Windows ofis ve muhasebe uygulamaları için C++ kütüphanesi.", ExpectedPublisher: "Microsoft Corporation"),
        new("Brave.Brave", "Brave Tarayıcı (x64)", "Brave Software", "Latest", "Tarayıcılar", null, "Microsoft WinGet", null, "Çok Dilli (Sistem Dili)", "Brave*", [], null, "Ücretsiz (Açık Kaynak)", "MPL-2.0", "Gizlilik odaklı yerleşik izleyici engelleyicili tarayıcı."),
        new("Google.Chrome", "Google Chrome Enterprise (x64 MSI)", "Google LLC", "Latest", "Tarayıcılar", "https://dl.google.com/dl/chrome/install/googlechromestandaloneenterprise64.msi", "Resmi MSI + WinGet", null, "Çok Dilli (Sistem Dili)", "Google Chrome*", ["/qn", "/norestart"], null, "Ücretsiz", "Ücretsiz Kurumsal (Freeware)", "GPO/Intune uyumlu kurumsal web tarayıcısı.", ExpectedPublisher: "Google LLC"),
        new("Microsoft.Edge", "Microsoft Edge Enterprise (x64 MSI)", "Microsoft Corporation", "Latest", "Tarayıcılar", "https://go.microsoft.com/fwlink/?linkid=2093437", "Resmi MSI + WinGet", null, "Çok Dilli (Sistem Dili)", "Microsoft Edge*", ["/qn", "/norestart"], null, "Ücretsiz", "Ücretsiz Kurumsal (Microsoft)", "Entra ID SSO ve IE Modu destekli kurumsal tarayıcı.", ExpectedPublisher: "Microsoft Corporation"),
        new("Mozilla.Firefox.ESR", "Mozilla Firefox ESR (x64 MSI)", "Mozilla", "153.9.0", "Tarayıcılar", "https://download-installer.cdn.mozilla.net/pub/firefox/releases/153.9.0esr/win64/tr/Firefox%20Setup%20153.9.0esr.msi", "Resmi MSI + WinGet", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tr-TR"] = "https://download-installer.cdn.mozilla.net/pub/firefox/releases/153.9.0esr/win64/tr/Firefox%20Setup%20153.9.0esr.msi", ["en-US"] = "https://download-installer.cdn.mozilla.net/pub/firefox/releases/153.9.0esr/win64/en-US/Firefox%20Setup%20153.9.0esr.msi" }, "Otomatik (Uygulama Diline Göre)", "Mozilla Firefox*", ["/qn", "/norestart"], null, "Ücretsiz (Açık Kaynak)", "MPL-2.0", "Uzun süreli güvenlik destekli (ESR) açık kaynak tarayıcı.", ExpectedPublisher: "Mozilla Corporation"),
        new("Vivaldi.Vivaldi", "Vivaldi Tarayıcı (x64)", "Vivaldi Technologies", "8.3", "Tarayıcılar", "https://downloads.vivaldi.com/stable/Vivaldi.8.3.4191.64.x64.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Vivaldi*", ["--vivaldi-silent", "--do-not-launch-chrome", "--system-level"], null, "Ücretsiz", "Ücretsiz (Freeware)", "Çalışma alanı ve sekme gruplarıyla üretkenlik tarayıcısı.", ExpectedPublisher: "Vivaldi Technologies AS"),
        new("voidtools.Everything", "Everything Dosya Arama (x64)", "voidtools", "1.4.1.1032", "Yardımcı Araçlar", "https://www.voidtools.com/Everything-1.4.1.1032.x64-Setup.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Otomatik Türkçe)", "Everything*", ["/S"], null, "Ücretsiz", "Ücretsiz (Freeware)", "NTFS disklerde anında ultra hızlı dosya arama.", ExpectedPublisher: "voidtools PTY LTD"),
        new("Microsoft.PowerToys", "Microsoft PowerToys (x64)", "Microsoft Corporation", "0.103.3551", "Yardımcı Araçlar", "https://github.com/microsoft/PowerToys/releases/download/v0.103.3551/PowerToysSetup-0.103.3551.0-x64.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Sistem Dili)", "PowerToys*", ["--silent", "--norestart"], null, "Ücretsiz (Açık Kaynak)", "MIT", "Pencere düzenleme, OCR metin yakalama ve üretkenlik paketi.", ExpectedPublisher: "Microsoft Corporation", AppxPackageFamily: "microsoft.powertoys_8wekyb3d8bbwe"),
        new("JAMSoftware.TreeSize.Free", "TreeSize Free", "JAM Software", "Latest", "Yardımcı Araçlar", "https://downloads.jam-software.de/treesize_free/TreeSizeFreeSetup.exe", "Resmi HTTPS + WinGet", null, "Çok Dilli (Türkçe Dahil)", "TreeSize Free*", ["/VERYSILENT", "/NORESTART"], null, "Ücretsiz", "Ücretsiz (Freeware / Pro Lisanslı)", "Disk alanı kullanımını görsel analiz etme aracı.", ExpectedPublisher: "JAM Software GmbH")
    ];

    public async Task<IReadOnlyList<OnlineCatalogEntry>> SearchLiveWinGetAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return SortAlphabetically(GetCuratedOfficeDatabase());
        }

        var sanitized = new string(query.Trim().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '+').ToArray())
            .TrimStart('-', ' '); // WinGet would read a leading dash as an option.
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return [];
        }

        try
        {
            // Each source is named, so that a source that somebody added to this computer is never asked.
            var results = await Task.WhenAll(
                SearchSourceAsync(sanitized, CommunitySource, cancellationToken),
                SearchSourceAsync(sanitized, StoreSource, cancellationToken)).ConfigureAwait(false);
            if (results.All(r => r is null))
            {
                return SortAlphabetically(GetCuratedOfficeDatabase()
                    .Where(e => e.DisplayName.Contains(sanitized, StringComparison.OrdinalIgnoreCase)
                        || e.WingetId.Contains(sanitized, StringComparison.OrdinalIgnoreCase)
                        || e.Category.Contains(sanitized, StringComparison.OrdinalIgnoreCase)
                        || e.SummaryDisplay.Contains(sanitized, StringComparison.OrdinalIgnoreCase)));
            }

            return SortAlphabetically(results.SelectMany(r => r ?? []));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return SortAlphabetically(GetCuratedOfficeDatabase()
                .Where(e => e.DisplayName.Contains(sanitized, StringComparison.OrdinalIgnoreCase)
                    || e.WingetId.Contains(sanitized, StringComparison.OrdinalIgnoreCase)
                    || e.Category.Contains(sanitized, StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>Null when WinGet gave no answer or found nothing.</summary>
    private async Task<IReadOnlyList<OnlineCatalogEntry>?> SearchSourceAsync(string query, string source, CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync(
            new ProcessExecutionRequest(
                FileName: _winget.Value,
                Arguments: ["search", "--query", query, "--source", source, "--accept-source-agreements", "--disable-interactivity", "--count", "40"],
                TimeoutSeconds: 25,
                Utf8Output: true),
            cancellationToken).ConfigureAwait(false);
        return result.TimedOut || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput)
            ? null
            : ParseWinGetSearchTable(result.StandardOutput, source);
    }

    /// <summary>
    /// Asks WinGet which install scope a package supports, because requesting an unsupported scope always fails.
    /// Returns null for machine-wide packages and when WinGet cannot be reached.
    /// </summary>
    public async Task<string?> ResolveInstallScopeAsync(string wingetId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(wingetId) || !wingetId.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+'))
        {
            return null;
        }

        try
        {
            if (await HasInstallerAsync(wingetId, "machine", cancellationToken).ConfigureAwait(false) != false)
            {
                return null;
            }

            return await HasInstallerAsync(wingetId, "user", cancellationToken).ConfigureAwait(false) switch
            {
                true => OnlineCatalogEntry.UserScope,
                false => OnlineCatalogEntry.UndeclaredScope,
                null => null
            };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }

    /// <summary>Null means the query itself failed.</summary>
    private async Task<bool?> HasInstallerAsync(string wingetId, string scope, CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync(
            new ProcessExecutionRequest(
                _winget.Value,
                ["show", "--id", wingetId, "--exact", "--source", "winget", "--scope", scope, "--accept-source-agreements", "--disable-interactivity"],
                TimeoutSeconds: 18,
                Utf8Output: true),
            cancellationToken).ConfigureAwait(false);

        // WinGet exits with 0 either way; only an applicable installer prints a SHA-256, in every display language.
        return result.TimedOut || result.ExitCode != 0
            ? null
            : System.Text.RegularExpressions.Regex.IsMatch(result.StandardOutput, @"\b[0-9a-fA-F]{64}\b");
    }

    /// <summary>
    /// Fetches live official package metadata (publisher, full description, license, homepage, installer info)
    /// directly from <c>winget show --id &lt;id&gt; --exact</c> for the Detail Inspector drawer.
    /// </summary>
    public async Task<LiveWinGetPackageDetails?> FetchLivePackageDetailsAsync(
        string wingetId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(wingetId))
        {
            return null;
        }

        var trimmed = wingetId.Trim();
        if (!trimmed.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+'))
        {
            return null;
        }

        try
        {
            var args = new List<string> { "show", "--id", trimmed, "--exact", "--accept-source-agreements", "--disable-interactivity" };
            args.Add("--source");
            args.Add(WinGetInstallerAdapter.IsMicrosoftStoreId(trimmed) ? StoreSource : CommunitySource);

            var result = await _processRunner.RunAsync(
                new ProcessExecutionRequest(_winget.Value, args, TimeoutSeconds: 18, Utf8Output: true),
                cancellationToken).ConfigureAwait(false);

            if (result.TimedOut || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return null;
            }

            return ParseWinGetShowOutput(trimmed, result.StandardOutput);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }

    public static LiveWinGetPackageDetails ParseWinGetShowOutput(string wingetId, string output)
    {
        var lines = output.Split(['\r', '\n']);
        string? publisher = null;
        string? description = null;
        string? license = null;
        string? pricing = null;
        string? homepage = null;
        string? installerType = null;
        string? installerUrl = null;

        var descBuilder = new List<string>();
        var readingDesc = false;

        foreach (var rawLine in lines)
        {
            if (readingDesc)
            {
                if (rawLine.StartsWith("  ", StringComparison.Ordinal))
                {
                    var trimmedDesc = rawLine.Trim();
                    if (!trimmedDesc.StartsWith("---", StringComparison.Ordinal))
                    {
                        descBuilder.Add(trimmedDesc);
                    }
                    continue;
                }
                else if (string.IsNullOrWhiteSpace(rawLine))
                {
                    continue;
                }
                else
                {
                    readingDesc = false;
                }
            }

            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;

            if (TryExtractField(trimmed, "Publisher:", out var pub) && publisher is null) publisher = pub;
            else if (TryExtractField(trimmed, "Publisher Url:", out var pubUrl) && homepage is null) homepage = NormalizeHttpsIfPossible(pubUrl);
            else if (TryExtractField(trimmed, "Homepage:", out var home)) homepage = NormalizeHttpsIfPossible(home);
            else if (TryExtractField(trimmed, "License:", out var lic) && !lic.StartsWith("ms-windows-store://", StringComparison.OrdinalIgnoreCase)) license = lic;
            else if (TryExtractField(trimmed, "Pricing:", out var price)) pricing = price;
            else if (TryExtractField(trimmed, "Installer Type:", out var iType)) installerType = iType;
            else if (TryExtractField(trimmed, "Installer Url:", out var iUrl)) installerUrl = iUrl;
            else if (trimmed.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
            {
                var inline = trimmed["Description:".Length..].Trim();
                if (!string.IsNullOrEmpty(inline))
                {
                    descBuilder.Add(inline);
                }
                readingDesc = true;
            }
        }

        if (descBuilder.Count > 0)
        {
            description = string.Join(" ", descBuilder.Where(s => !string.IsNullOrWhiteSpace(s)).Take(4));
            if (description.Length > 420)
            {
                description = description[..417].TrimEnd() + "…";
            }
        }

        return new LiveWinGetPackageDetails(wingetId, publisher, description, license, pricing, homepage, installerType, installerUrl);
    }

    private static bool TryExtractField(string line, string prefix, out string value)
    {
        if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = line[prefix.Length..].Trim();
            return !string.IsNullOrWhiteSpace(value);
        }

        value = string.Empty;
        return false;
    }

    private static string? NormalizeHttpsIfPossible(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + url["http://".Length..];
        }

        return url;
    }

    /// <summary>Packages saved by an earlier version know no family, so their MSIX edition would never be recognised.</summary>
    public static void AddMissingPackageFamilies(IEnumerable<PackageDefinition> packages, IReadOnlyList<OnlineCatalogEntry> catalog)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(catalog);

        var families = catalog.Where(e => e.AppxPackageFamily is not null)
            .ToDictionary(e => e.WingetId, e => e.AppxPackageFamily, StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            if (package.Detection is { AppxPackageFamily: null } detection
                && package.Source.WingetId is { } id
                && families.TryGetValue(id.Trim(), out var family))
            {
                detection.AppxPackageFamily = family;
            }
        }
    }

    public static PackageDefinition ToPackageDefinition(OnlineCatalogEntry entry, string? preferredLanguage = "tr-TR")
    {
        ArgumentNullException.ThrowIfNull(entry);
        var effectiveLang = string.IsNullOrWhiteSpace(preferredLanguage) ? "tr-TR" : preferredLanguage.Trim();
        var id = new string(entry.WingetId.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');

        var resolvedUrl = entry.ResolveDownloadUrl(effectiveLang);
        var fileName = string.Empty;
        var installerType = InstallerType.WinGet;
        var silentArgs = entry.ResolveSilentArgs(effectiveLang);

        if (!string.IsNullOrWhiteSpace(resolvedUrl)
            && Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var uri))
        {
            fileName = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext) || ext.Length > 12)
            {
                // Redirect endpoints like aka.ms or /download/latest/win64 -> infer extension cleanly from silent args/name.
                var isMsiHint = entry.DisplayName.Contains("MSI)", StringComparison.OrdinalIgnoreCase)
                    || entry.SourceLabel.Contains("MSI", StringComparison.OrdinalIgnoreCase)
                    || silentArgs.Any(a => a.Equals("/qn", StringComparison.OrdinalIgnoreCase));
                ext = isMsiHint ? ".msi" : ".exe";
                fileName = $"{id}{ext}";
            }

            if (entry.LocalizedDownloadUrls is { Count: > 1 })
            {
                var stem = Path.GetFileNameWithoutExtension(fileName);
                var langTag = effectiveLang.Split('-')[0].ToLowerInvariant();
                if (!stem.EndsWith($"-{langTag}", StringComparison.OrdinalIgnoreCase))
                {
                    fileName = $"{stem}-{langTag}{ext}";
                }
            }

            installerType = ext switch
            {
                ".msi" => InstallerType.Msi,
                ".msix" or ".msixbundle" or ".appx" => InstallerType.MsixBundle,
                _ => InstallerType.ExeCustom
            };

            if (silentArgs.Count == 0)
            {
                silentArgs = installerType switch
                {
                    InstallerType.Msi => ["/qn", "/norestart"],
                    InstallerType.MsixBundle => [],
                    _ => ["/S"]
                };
            }
        }

        var isStore = entry.IsMicrosoftStorePackage;
        var isPerUser = isStore || string.Equals(entry.InstallScope, OnlineCatalogEntry.UserScope, StringComparison.OrdinalIgnoreCase);
        var isAppx = installerType == InstallerType.MsixBundle || isStore;
        var family = string.IsNullOrWhiteSpace(entry.AppxPackageFamily) ? null : entry.AppxPackageFamily.Trim();
        DetectionRule? detection = null;
        if (isAppx && family is not null)
        {
            detection = new DetectionRule { Type = DetectionType.AppxPackageFamily, Target = family };
        }
        else if (!string.IsNullOrWhiteSpace(entry.DetectionDisplayName))
        {
            detection = new DetectionRule
            {
                Type = isAppx ? DetectionType.AppxPackageFamily : DetectionType.RegistryUninstall,
                Target = entry.DetectionDisplayName.Trim(),
                AppxPackageFamily = family
            };
        }

        return new PackageDefinition
        {
            Id = id,
            DisplayName = entry.DisplayName,
            Vendor = entry.Vendor,
            Version = entry.Version,
            Category = entry.Category,
            InstallerType = installerType,
            Scope = isPerUser ? InstallScope.PerUser : InstallScope.PerMachine,
            RequiresElevation = !isPerUser,
            Detection = detection,
            LicenseNote = $"{entry.PricingDisplay} · {entry.LicenseDisplay}",
            Source = new PackageSource
            {
                RelativePath = fileName,
                OfficialDownloadUrl = resolvedUrl,
                ExpectedPublisher = string.IsNullOrWhiteSpace(resolvedUrl) ? null : entry.ExpectedPublisher,
                WingetId = entry.WingetId,
                WingetScopeUndeclared = string.Equals(entry.InstallScope, OnlineCatalogEntry.UndeclaredScope, StringComparison.OrdinalIgnoreCase),
                OfflineSupported = !string.IsNullOrWhiteSpace(fileName),
                OnlineSupported = true,
                Origin = PackageOrigin.OnlineWinGet,
                AllowOnlineUpdateCheck = true,
                UpdatePolicy = UpdatePolicy.AskBeforeDownload
            },
            SilentArguments = silentArgs
        };
    }

    /// <param name="searchedSource">The only source that was asked; WinGet then prints no source column.</param>
    public static IReadOnlyList<OnlineCatalogEntry> ParseWinGetSearchTable(string output, string? searchedSource = null)
    {
        var results = new List<OnlineCatalogEntry>();
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var separatorIndex = Array.FindIndex(lines, l => l.TrimStart().StartsWith("----", StringComparison.Ordinal));
        if (separatorIndex < 1)
        {
            return results;
        }

        // The longest value of a column is followed by one space only, so the columns are taken from the heading.
        var columns = WinGetUpgradeTable.FindColumns(lines[separatorIndex - 1]);
        if (columns.Length < 3)
        {
            return results;
        }

        for (var i = separatorIndex + 1; i < lines.Length; i++)
        {
            var cells = WinGetUpgradeTable.ToCells(lines[i]);
            var name = WinGetUpgradeTable.Cell(cells, columns, 0);
            var id = WinGetUpgradeTable.Cell(cells, columns, 1);
            var version = WinGetUpgradeTable.Cell(cells, columns, 2);
            var source = searchedSource ?? WinGetUpgradeTable.Cell(cells, columns, columns.Length - 1);
            if (source is not (CommunitySource or StoreSource) || version.Length == 0 || id.Contains(' ', StringComparison.Ordinal))
            {
                continue;
            }

            var isWingetId = id.Contains('.', StringComparison.Ordinal);
            var isStoreId = WinGetInstallerAdapter.IsMicrosoftStoreId(id);
            if (string.IsNullOrWhiteSpace(id) || (!isWingetId && !isStoreId))
            {
                continue;
            }

            var effectiveSource = isStoreId ? StoreSource : source;
            var vendor = isWingetId ? id.Split('.')[0] : "Microsoft Store";
            var cleanVersion = string.Equals(version, "Unknown", StringComparison.OrdinalIgnoreCase) ? "Latest" : version;

            results.Add(new OnlineCatalogEntry(
                WingetId: id,
                DisplayName: name,
                Vendor: vendor,
                Version: cleanVersion,
                Category: effectiveSource == "msstore" ? "Microsoft Store (Canlı)" : "Microsoft WinGet (Canlı)",
                OfficialDownloadUrl: null,
                SourceLabel: effectiveSource == "msstore" ? "Microsoft Store (WinGet)" : "Microsoft WinGet (Canlı)",
                LocalizedDownloadUrls: null,
                LanguageSupportLabel: "Otomatik (WinGet / Store)",
                DetectionDisplayName: name + "*",
                PricingTier: effectiveSource == "msstore" ? "Microsoft Store" : "WinGet Deposu",
                LicenseType: "Üretici / Resmi Depo Lisansı (detay için satıra tıklayın)",
                Summary: $"Resmi {(effectiveSource == "msstore" ? "Microsoft Store" : "Microsoft WinGet")} paketi ({id}). Detaylı açıklama ve lisans bilgisi için satıra tıklayın.",
                ShortLicense: effectiveSource == "msstore" ? "Store Lisansı" : "Resmi Lisans",
                IconDomain: null,
                BrandColor: effectiveSource == "msstore" ? "#0078D4" : "#2563EB",
                HomepageUrl: null,
                WingetSource: effectiveSource));
        }

        return SortAlphabetically(results);
    }
}
