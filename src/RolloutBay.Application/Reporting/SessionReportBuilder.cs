using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RolloutBay.Domain.Enums;
using RolloutBay.Application.Setup;
using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Reporting;

public sealed record GeneratedReportFiles(
    string JsonPath,
    string MarkdownPath,
    string HtmlPath);

public sealed record SessionHistoryItem(
    string JsonPath,
    string? HtmlPath,
    InstallSessionSummary Summary)
{
    public string DisplayLabel =>
        $"{Summary.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {Summary.MachineName}  ·  ✓{Summary.SucceededCount} / ⊘{Summary.SkippedCount} / ✕{Summary.FailedCount}";

    public DateTimeOffset StartedAtLocal => Summary.StartedAtUtc.ToLocalTime();

    public string AppNames => string.Join(", ", Summary.Outcomes.Select(o => o.PackageName));

    public bool HasFailures => Summary.FailedCount > 0;

    /// <summary>Something was stopped or left out, so the session must not look finished.</summary>
    public bool IsIncomplete => Summary.Outcomes.Any(o => !SetupScreen.IsOnThisPc(o));
}

/// <summary>
/// Generates structured deployment session summary reports in JSON, Markdown, and HTML formats
/// with full Turkish (tr-TR) and English (en-US) localization support, and safely loads past session history.
/// </summary>
public static class SessionReportBuilder
{
    private const long MaxReportJsonSizeBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<IReadOnlyList<SessionHistoryItem>> LoadHistoryAsync(
        string reportsDirectory,
        int maxItems = 30,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reportsDirectory) || !Directory.Exists(reportsDirectory))
        {
            return [];
        }

        var files = new DirectoryInfo(reportsDirectory)
            .EnumerateFiles("report-*.json", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(Math.Clamp(maxItems, 1, 100))
            .ToList();

        var results = new List<SessionHistoryItem>(files.Count);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Length <= 0 || file.Length > MaxReportJsonSizeBytes)
            {
                continue;
            }

            try
            {
                await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                var summary = await JsonSerializer.DeserializeAsync<InstallSessionSummary>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
                if (summary is null) continue;

                var candidateHtml = Path.ChangeExtension(file.FullName, ".html");
                var htmlPath = File.Exists(candidateHtml) ? candidateHtml : null;
                results.Add(new SessionHistoryItem(file.FullName, htmlPath, summary));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Skip corrupt or unreadable historical report safely.
            }
        }

        return results.OrderByDescending(r => r.Summary.StartedAtUtc).ToList();
    }

    /// <summary>For a locked computer: sessions that name an app outside the visible sets are left out.</summary>
    public static IReadOnlyList<SessionHistoryItem> OnlyWithApps(IEnumerable<SessionHistoryItem> sessions, IEnumerable<string> visibleIds)
    {
        var visible = visibleIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return sessions.Where(s => s.Summary.Outcomes.All(o => visible.Contains(o.PackageId))).ToList();
    }

    public static string BuildJson(InstallSessionSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return JsonSerializer.Serialize(summary, JsonOptions);
    }

    public static string BuildMarkdown(InstallSessionSummary summary, string language = "en-US")
    {
        ArgumentNullException.ThrowIfNull(summary);
        var isTr = language.StartsWith("tr", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine(isTr ? "# RolloutBay Kurulum Oturumu Raporu" : "# RolloutBay Deployment Session Report");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **{(isTr ? "Oturum Kimliği" : "Session ID")}:** `{summary.SessionId:D}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **{(isTr ? "Cihaz" : "Machine")}:** `{SanitizeMarkdownInline(summary.MachineName)}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **{(isTr ? "Kullanıcı" : "User")}:** `{SanitizeMarkdownInline(summary.UserIdentity)}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **{(isTr ? "Kurulum Kaynağı" : "Mode")}:** `{FormatMode(summary.Mode, isTr)}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **{(isTr ? "Başlangıç (UTC)" : "Started (UTC)")}:** `{summary.StartedAtUtc:O}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **{(isTr ? "Bitiş (UTC)" : "Finished (UTC)")}:** `{summary.FinishedAtUtc:O}`");
        sb.AppendLine(isTr
            ? string.Format(
                CultureInfo.InvariantCulture,
                "- **Özet:** Başarılı: **{0}**, Atlanan: **{1}**, Başarısız: **{2}**, Durdurulan: **{3}**, Yeniden Başlatma Önerilir: **{4}**",
                summary.SucceededCount,
                summary.SkippedCount,
                summary.FailedCount,
                summary.CancelledCount,
                summary.RebootRecommended ? "Evet" : "Hayır")
            : string.Format(
                CultureInfo.InvariantCulture,
                "- **Summary:** Succeeded: **{0}**, Skipped: **{1}**, Failed: **{2}**, Stopped: **{3}**, Reboot Recommended: **{4}**",
                summary.SucceededCount,
                summary.SkippedCount,
                summary.FailedCount,
                summary.CancelledCount,
                summary.RebootRecommended ? "Yes" : "No"));
        sb.AppendLine();
        sb.AppendLine(isTr
            ? "| Yazılım | Sürüm | Durum | Çıkış Kodu | Kategori | Süre (sn) | Açıklama |"
            : "| Package | Version | Status | Exit Code | Category | Duration (s) | Message |");
        sb.AppendLine("| :--- | :--- | :--- | :---: | :--- | ---: | :--- |");

        foreach (var o in summary.Outcomes)
        {
            var exitCode = o.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-";
            var duration = o.Duration.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture);
            var safeName = SanitizeMarkdownCell(o.PackageName);
            var safeId = SanitizeMarkdownInline(o.PackageId);
            var safeVersion = SanitizeMarkdownCell(o.Version);
            var safeMessage = SanitizeMarkdownCell(o.Message);

            sb.AppendLine(CultureInfo.InvariantCulture, $"| {safeName} (`{safeId}`) | {safeVersion} | {FormatStatus(o.Status, isTr)} | {exitCode} | {o.ErrorCategory} | {duration} | {safeMessage} |");
        }

        return sb.ToString();
    }

    public static string BuildHtml(InstallSessionSummary summary, string language = "en-US")
    {
        ArgumentNullException.ThrowIfNull(summary);
        var isTr = language.StartsWith("tr", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine(isTr ? "<html lang=\"tr\">" : "<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline';\" />");
        sb.AppendLine(isTr ? "  <title>RolloutBay Kurulum Raporu</title>" : "  <title>RolloutBay Session Report</title>");
        sb.AppendLine("  <style>body{font-family:'Segoe UI Variable Text','Segoe UI',Arial,sans-serif;margin:0;padding:32px;color:#0f172a;background:#f4f6fa}.wrap{max-width:1100px;margin:0 auto}.hdr{background:linear-gradient(135deg,#0f172a,#1e293b);color:#f8fafc;padding:24px 28px;border-radius:14px;margin-bottom:20px}.hdr h1{font-size:21px;margin:0 0 6px}.hdr p{margin:0;font-size:13px;color:#cbd5e1}.kpis{display:grid;grid-template-columns:repeat(5,1fr);gap:12px;margin-bottom:20px}.kpi{background:#fff;border:1px solid #e2e8f0;border-radius:11px;padding:14px 18px}.kpi .lbl{font-size:12px;font-weight:600;color:#64748b}.kpi .val{font-size:26px;font-weight:700;margin-top:4px}.ok{color:#059669}.warn{color:#d97706}.err{color:#e11d48}table{border-collapse:collapse;width:100%;background:#fff;border:1px solid #e2e8f0;border-radius:12px;overflow:hidden}th,td{border-bottom:1px solid #e2e8f0;padding:11px 14px;text-align:left;font-size:13px}th{background:#f8fafc;color:#475569;font-weight:600;font-size:12px}.badge{display:inline-block;padding:3px 9px;border-radius:6px;font-size:11.5px;font-weight:600}.b-ok{background:#ecfdf5;color:#059669;border:1px solid #a7f3d0}.b-warn{background:#fffbeb;color:#b45309;border:1px solid #fde68a}.b-err{background:#fff1f2;color:#be123c;border:1px solid #fecdd3}.foot{margin-top:16px;font-size:11.5px;color:#64748b;text-align:right}</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <div class=\"wrap\">");
        sb.AppendLine("  <div class=\"hdr\">");
        sb.AppendLine(isTr ? "    <h1>RolloutBay Kurulum Oturumu Raporu</h1>" : "    <h1>RolloutBay Deployment Session Report</h1>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <p>{(isTr ? "Cihaz" : "Machine")}: <strong>{Encode(summary.MachineName)}</strong> &middot; {(isTr ? "Kullanıcı" : "User")}: <strong>{Encode(summary.UserIdentity)}</strong> &middot; {(isTr ? "Kaynak" : "Mode")}: <strong>{Encode(FormatMode(summary.Mode, isTr))}</strong> &middot; ID: {Encode(summary.SessionId.ToString("D"))}</p>");
        sb.AppendLine("  </div>");
        sb.AppendLine("  <div class=\"kpis\">");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <div class=\"kpi\"><div class=\"lbl\">{(isTr ? "Başarılı" : "Succeeded")}</div><div class=\"val ok\">{summary.SucceededCount}</div></div>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <div class=\"kpi\"><div class=\"lbl\">{(isTr ? "Atlanan" : "Skipped")}</div><div class=\"val warn\">{summary.SkippedCount}</div></div>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <div class=\"kpi\"><div class=\"lbl\">{(isTr ? "Başarısız" : "Failed")}</div><div class=\"val err\">{summary.FailedCount}</div></div>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <div class=\"kpi\"><div class=\"lbl\">{(isTr ? "Durdurulan" : "Stopped")}</div><div class=\"val warn\">{summary.CancelledCount}</div></div>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <div class=\"kpi\"><div class=\"lbl\">{(isTr ? "Yeniden Başlatma" : "Reboot Required")}</div><div class=\"val\">{(summary.RebootRecommended ? (isTr ? "Önerilir" : "Yes") : (isTr ? "Gerekmez" : "No"))}</div></div>");
        sb.AppendLine("  </div>");
        sb.AppendLine("  <table>");
        sb.AppendLine(isTr
            ? "    <thead><tr><th>Yazılım</th><th>Sürüm</th><th>Durum</th><th>Çıkış Kodu</th><th>Kategori</th><th>Süre (sn)</th><th>Açıklama</th></tr></thead>"
            : "    <thead><tr><th>Package</th><th>Version</th><th>Status</th><th>Exit Code</th><th>Category</th><th>Duration (s)</th><th>Message</th></tr></thead>");
        sb.AppendLine("    <tbody>");

        foreach (var o in summary.Outcomes)
        {
            var exitCode = o.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-";
            var duration = o.Duration.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture);
            var badgeClass = o.Status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired
                ? "b-ok"
                : o.Status == InstallStatus.Failed ? "b-err" : "b-warn";

            sb.AppendLine(CultureInfo.InvariantCulture, $"      <tr><td><strong>{Encode(o.PackageName)}</strong> <span style=\"color:#64748b\">({Encode(o.PackageId)})</span></td><td>{Encode(o.Version)}</td><td><span class=\"badge {badgeClass}\">{Encode(FormatStatus(o.Status, isTr))}</span></td><td>{Encode(exitCode)}</td><td>{Encode(o.ErrorCategory.ToString())}</td><td>{Encode(duration)}</td><td>{Encode(o.Message)}</td></tr>");
        }

        sb.AppendLine("    </tbody>");
        sb.AppendLine("  </table>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <div class=\"foot\">RolloutBay &middot; {Encode(summary.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture))}</div>");
        sb.AppendLine("  </div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        return sb.ToString();
    }

    public static Task<GeneratedReportFiles> WriteAllFormatsAsync(
        InstallSessionSummary summary,
        string reportsDirectory,
        CancellationToken cancellationToken = default) =>
        WriteAllFormatsAsync(summary, reportsDirectory, "en-US", cancellationToken);

    public static async Task<GeneratedReportFiles> WriteAllFormatsAsync(
        InstallSessionSummary summary,
        string reportsDirectory,
        string language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportsDirectory);

        Directory.CreateDirectory(reportsDirectory);
        var stamp = $"{summary.StartedAtUtc:yyyyMMdd-HHmmss}-{summary.SessionId:N}";

        var jsonPath = Path.Combine(reportsDirectory, $"report-{stamp}.json");
        var mdPath = Path.Combine(reportsDirectory, $"report-{stamp}.md");
        var htmlPath = Path.Combine(reportsDirectory, $"report-{stamp}.html");

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllTextAsync(jsonPath, BuildJson(summary), utf8NoBom, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(mdPath, BuildMarkdown(summary, language), utf8NoBom, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(htmlPath, BuildHtml(summary, language), utf8NoBom, cancellationToken).ConfigureAwait(false);

        return new GeneratedReportFiles(jsonPath, mdPath, htmlPath);
    }

    private static string FormatMode(InstallMode mode, bool isTr) => (mode, isTr) switch
    {
        (InstallMode.HybridOfflineFirst, true) => "Otomatik",
        (InstallMode.HybridOfflineFirst, false) => "Automatic",
        (InstallMode.OfflineOnly, true) => "Yalnızca kurulum klasörü",
        (InstallMode.OfflineOnly, false) => "Installer folder only",
        (InstallMode.OnlineOnly, true) => "Yalnızca internet",
        (InstallMode.OnlineOnly, false) => "Internet only",
        _ => mode.ToString()
    };

    private static string FormatStatus(InstallStatus status, bool isTr)
    {
        if (!isTr) return status.ToString();
        return status switch
        {
            InstallStatus.Succeeded => "Başarılı",
            InstallStatus.SucceededRebootRequired => "Başarılı (Yeniden Başlatma)",
            InstallStatus.SkippedAlreadyInstalled => "Zaten Kurulu",
            InstallStatus.SkippedDependencyFailed => "Ön Koşul Atlandı",
            InstallStatus.SkippedIncompatible => "Uyumsuz",
            InstallStatus.Cancelled => "İptal Edildi",
            InstallStatus.Failed => "Başarısız",
            _ => status.ToString()
        };
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string SanitizeMarkdownCell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    private static string SanitizeMarkdownInline(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return SanitizeMarkdownCell(value).Replace("`", "'", StringComparison.Ordinal);
    }
}
