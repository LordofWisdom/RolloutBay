using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RolloutBay.Domain.Abstractions;

namespace RolloutBay.Infrastructure.Diagnostics;

public sealed record DiagnosticSanitizationContext(
    string? MachineName = null,
    string? UserName = null,
    string? UserDomainName = null,
    IReadOnlyList<string>? CustomRedactionTerms = null);

public sealed record DiagnosticLogItem(
    string Timestamp,
    string Severity,
    string Operation,
    string PackageId,
    string Message);

public sealed record MaskedGitHubIssueReport(
    string SuggestedTitle,
    string MarkdownBody,
    string? GitHubNewIssueUrl,
    bool HasConfiguredIssueTracker,
    int TotalRedactionsCount,
    IReadOnlyList<string> RedactedCategories);

/// <summary>
/// Masks personal, corporate, and critical device identifiers (usernames, machine names,
/// corporate domains, UNC/NAS paths, user profile paths, IPv4/IPv6/MAC addresses, SIDs, emails,
/// and credentials) by default before logs or diagnostics are shared to GitHub Issues.
/// </summary>
public static partial class DiagnosticSanitizer
{
    public const string DefaultGitHubIssuesBaseUrl = "https://github.com/LordofWisdom";

    [GeneratedRegex(@"(?i)(?:[A-Z]:\\Users\\)([^\\/\r\n""'<>|]+)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserProfilePathRegex();

    [GeneratedRegex(@"\\\\([A-Za-z0-9\.\-_]+)\\([^\\/\r\n""'<>|\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex UncSharePathRegex();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4Regex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex MacAddressRegex();

    [GeneratedRegex(@"\bS-1-\d+(?:-\d+){2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsSidRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?i)\b([A-Za-z0-9\-_]+\\)([A-Za-z0-9\.\-_]+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex DomainUserRegex();

    [GeneratedRegex(@"(?i)\b[A-Za-z0-9\-_]+\.(?:local|corp|internal|lan|intra|ad|home\.arpa)\b", RegexOptions.CultureInvariant)]
    private static partial Regex InternalFqdnRegex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{0,4}\b", RegexOptions.CultureInvariant)]
    private static partial Regex IPv6Regex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex JwtTokenRegex();

    [GeneratedRegex(@"(?i)\b(sig|sas|token|apikey|api_key|access_token|secret|password|pwd)=([^&\s""'<>]+)", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretRegex();

    public static (string SanitizedText, int RedactionCount, HashSet<string> Categories) SanitizeText(
        string? input,
        DiagnosticSanitizationContext? context = null)
    {
        var categories = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(input))
        {
            return (string.Empty, 0, categories);
        }

        var count = 0;

        // 1. Existing secret/token/password + JWT + URL query secret redaction
        var text = SecretRedactor.Redact(input);
        if (!string.Equals(text, input, StringComparison.Ordinal))
        {
            count++;
            categories.Add("Parola / Token");
        }

        text = ReplaceAndCount(text, JwtTokenRegex(), "<MASKELI_JWT_TOKEN>", ref count, categories, "JWT / OAuth Token");
        text = ReplaceAndCount(text, QuerySecretRegex(), "$1=<MASKELI_GIZLI>", ref count, categories, "URL Gizli Parametre");

        // 2. Windows user profile path (C:\Users\<Name>\...)
        text = ReplaceAndCount(text, WindowsUserProfilePathRegex(), @"C:\Users\<MASKELI_KULLANICI>", ref count, categories, "Kullanıcı Klasör Yolu");

        // 3. UNC / NAS paths (\\server\share)
        text = ReplaceAndCount(text, UncSharePathRegex(), @"\\<MASKELI_SUNUCU>\<MASKELI_PAYLASIM>", ref count, categories, "NAS / UNC Ağ Yolu");

        // 4. Emails
        text = ReplaceAndCount(text, EmailRegex(), "<MASKELI_EPOSTA>", ref count, categories, "E-Posta");

        // 5. Windows Security Identifiers (SID)
        text = ReplaceAndCount(text, WindowsSidRegex(), "<MASKELI_SID>", ref count, categories, "Cihaz SID");

        // 6. MAC, IPv4 & IPv6 addresses
        text = ReplaceAndCount(text, MacAddressRegex(), "<MASKELI_MAC>", ref count, categories, "MAC Adresi");
        text = ReplaceAndCount(text, IPv4Regex(), "<MASKELI_IP>", ref count, categories, "IP Adresi");
        text = IPv6Regex().Replace(text, match =>
        {
            // Avoid redacting simple HH:mm:ss timestamps (which have exactly 2 colons and only 2-digit decimal segments)
            var val = match.Value;
            if (val.Length == 8 && val[2] == ':' && val[5] == ':' && val.All(c => c == ':' || char.IsAsciiDigit(c)))
            {
                return val;
            }

            count++;
            categories.Add("IPv6 Adresi");
            return "<MASKELI_IPV6>";
        });

        // 7. Internal corporate FQDNs (*.corp, *.local, *.internal, *.lan)
        text = ReplaceAndCount(text, InternalFqdnRegex(), "<MASKELI_KURUM_ALANADI>", ref count, categories, "Kurumsal Alan Adı");

        // 8. Exact host / user / domain literals from runtime context
        var machineName = context?.MachineName ?? System.Environment.MachineName;
        var userName = context?.UserName ?? System.Environment.UserName;
        var userDomain = context?.UserDomainName ?? System.Environment.UserDomainName;

        text = ReplaceLiteralSafe(text, userDomain, "<MASKELI_DOMAIN>", ref count, categories, "Şirket / Domain");
        text = ReplaceLiteralSafe(text, machineName, "<MASKELI_CIHAZ>", ref count, categories, "Cihaz Adı");
        text = ReplaceLiteralSafe(text, userName, "<MASKELI_KULLANICI>", ref count, categories, "Kullanıcı Adı");

        if (context?.CustomRedactionTerms is not null)
        {
            foreach (var term in context.CustomRedactionTerms)
            {
                text = ReplaceLiteralSafe(text, term, "<MASKELI_OZEL>", ref count, categories, "Özel Kurum Verisi");
            }
        }

        // 9. Remaining DOMAIN\User patterns (avoiding safe Windows built-ins like NT AUTHORITY\SYSTEM)
        text = DomainUserRegex().Replace(text, match =>
        {
            var raw = match.Value;
            if (raw.StartsWith("NT ", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("catalog\\", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("config\\", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("installers\\", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("logs\\", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("reports\\", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("MASKELI_", StringComparison.Ordinal))
            {
                return raw;
            }

            count++;
            categories.Add("Domain\\Kullanıcı");
            return @"<MASKELI_DOMAIN>\<MASKELI_KULLANICI>";
        });

        return (text, count, categories);
    }

    public static MaskedGitHubIssueReport BuildGitHubIssueReport(
        SystemEnvironmentSnapshot environment,
        string appVersion,
        string installModeDisplay,
        IReadOnlyList<DiagnosticLogItem> logs,
        string? operatorSummary = null,
        DiagnosticSanitizationContext? context = null,
        bool maskSensitiveData = true,
        string? issueTrackerRepoUrl = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(logs);

        var totalRedactions = 0;
        var allCategories = new HashSet<string>(StringComparer.Ordinal);

        string Process(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (!maskSensitiveData)
            {
                return SecretRedactor.Redact(value);
            }

            var (sanitized, count, cats) = SanitizeText(value, context);
            totalRedactions += count;
            foreach (var c in cats)
            {
                allCategories.Add(c);
            }

            return sanitized;
        }

        var safeHost = maskSensitiveData ? "<MASKELI_CIHAZ>" : environment.MachineName;
        var safeUser = maskSensitiveData ? "<MASKELI_DOMAIN>\\<MASKELI_KULLANICI>" : environment.UserIdentity;
        if (maskSensitiveData)
        {
            totalRedactions += 2;
            allCategories.Add("Cihaz Adı");
            allCategories.Add("Kullanıcı / Domain");
        }

        var errorLogs = logs.Where(l =>
            l.Severity.Contains("Hata", StringComparison.OrdinalIgnoreCase)
            || l.Severity.Contains("Error", StringComparison.OrdinalIgnoreCase)
            || l.Severity.Contains("Uyarı", StringComparison.OrdinalIgnoreCase)).ToList();

        var suggestedTitle = errorLogs.Count > 0
            ? $"[Teşhis] {Process(errorLogs[0].Operation)} — RolloutBay {appVersion}"
            : $"[Hata / Geri Bildirim] RolloutBay {appVersion} Teşhis Raporu";

        var sb = new StringBuilder();
        sb.AppendLine("## RolloutBay Teşhis ve Hata Bildirimi");
        sb.AppendLine();
        sb.AppendLine(maskSensitiveData
            ? "> 🔒 **Gizlilik Koruması Aktif:** Kişisel kullanıcı adı, şirket/domain adı, cihaz adı, IP/MAC/SID ve ağ/klasör yolları otomatik olarak maskelenmiştir."
            : "> ⚠️ **Uyarı:** Gizlilik maskelemesi kullanıcı tarafından kapatıldı (yalnızca parola/token maskeli).");
        sb.AppendLine();
        sb.AppendLine("### 1. Sorun Özeti");
        sb.AppendLine(string.IsNullOrWhiteSpace(operatorSummary)
            ? "_Lütfen karşılaştığınız sorunu ve adımları kısaca buraya yazın._"
            : Process(operatorSummary));
        sb.AppendLine();
        sb.AppendLine("### 2. Sistem ve Ortam Bilgisi");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **RolloutBay Sürümü:** `{appVersion}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **İşletim Sistemi:** `{environment.OsDescription}` (Build `{environment.OsVersion.Build}`, `{environment.Architecture}`)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Yönetici Yetkisi (UI):** `{(environment.IsElevated ? "Evet (Elevated)" : "Hayır (Standart Kullanıcı - Önerilen)")}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Kurulum Kaynağı Modu:** `{installModeDisplay}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Cihaz / Kullanıcı:** `{safeHost}` / `{safeUser}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Rapor Zamanı (UTC):** `{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z`");
        sb.AppendLine();
        sb.AppendLine("### 3. Maskelenmiş Log Kayıtları (Son 40 Kayıt)");
        sb.AppendLine("```text");
        foreach (var row in logs.Take(40))
        {
            var safePkg = string.IsNullOrWhiteSpace(row.PackageId) ? "-" : Process(row.PackageId);
            var safeMsg = Process(row.Message);
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{row.Timestamp}] [{row.Severity}] [{row.Operation}] ({safePkg}) {safeMsg}");
        }

        if (logs.Count == 0)
        {
            sb.AppendLine("(Henüz oturum log kaydı yok)");
        }

        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine("_RolloutBay Gizlilik Korumalı Teşhis Oluşturucu tarafından üretildi — Geliştirici: Mustafa Gültekin (https://github.com/LordofWisdom)_");

        var markdown = sb.ToString();
        string? githubUrl = null;
        var hasTracker = false;

        if (TryNormalizeGitHubRepoUrl(issueTrackerRepoUrl, out var normalizedRepo))
        {
            var encodedTitle = Uri.EscapeDataString(suggestedTitle);
            var bodyPreview = markdown.Length > 1400
                ? markdown[..1400] + "\n\n...(Tam maskeli rapor panoya kopyalandı, Ctrl+V ile yapıştırabilirsiniz)..."
                : markdown;
            var encodedBody = Uri.EscapeDataString(bodyPreview);
            githubUrl = $"{normalizedRepo}/issues/new?title={encodedTitle}&body={encodedBody}";
            hasTracker = true;
        }

        return new MaskedGitHubIssueReport(
            SuggestedTitle: suggestedTitle,
            MarkdownBody: markdown,
            GitHubNewIssueUrl: githubUrl,
            HasConfiguredIssueTracker: hasTracker,
            TotalRedactionsCount: totalRedactions,
            RedactedCategories: allCategories.OrderBy(c => c, StringComparer.Ordinal).ToList());
    }

    public static bool TryNormalizeGitHubRepoUrl(string? repoUrl, out string normalizedRepoUrl)
    {
        normalizedRepoUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(repoUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(repoUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Must have at least /owner/repo (2 non-empty segments)
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return false;
        }

        normalizedRepoUrl = $"https://github.com/{segments[0]}/{segments[1]}";
        return true;
    }

    private static string ReplaceAndCount(
        string text,
        Regex regex,
        string replacement,
        ref int count,
        HashSet<string> categories,
        string categoryName)
    {
        var matches = regex.Matches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        count += matches.Count;
        categories.Add(categoryName);
        return regex.Replace(text, replacement);
    }

    private static string ReplaceLiteralSafe(
        string text,
        string? literal,
        string placeholder,
        ref int count,
        HashSet<string> categories,
        string categoryName)
    {
        if (string.IsNullOrWhiteSpace(literal) || literal.Trim().Length < 2)
        {
            return text;
        }

        var escaped = Regex.Escape(literal.Trim());
        var regex = new Regex(escaped, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var matches = regex.Matches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        count += matches.Count;
        categories.Add(categoryName);
        return regex.Replace(text, placeholder);
    }
}
