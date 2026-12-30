using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Configuration;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Diagnostics;

namespace RolloutBay.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // Settings Properties
    public string SourcePathSetting { get => _sourcePathSetting; set => SetProperty(ref _sourcePathSetting, value); }
    public string CachePathSetting { get => _cachePathSetting; set => SetProperty(ref _cachePathSetting, value); }
    public bool RequireSha256Setting { get => _requireSha256Setting; set => SetProperty(ref _requireSha256Setting, value); }
    public bool RequireAuthenticodeSetting { get => _requireAuthenticodeSetting; set => SetProperty(ref _requireAuthenticodeSetting, value); }
    public bool AllowOnlineFallbackSetting { get => _allowOnlineFallbackSetting; set => SetProperty(ref _allowOnlineFallbackSetting, value); }
    public bool EnableWinGetSetting { get => _enableWinGetSetting; set => SetProperty(ref _enableWinGetSetting, value); }

    public bool HasConfiguredGitHubRepo =>
        DiagnosticSanitizer.TryNormalizeGitHubRepoUrl(IssueTrackerRepoUrlSetting, out _);

    public string IssueTrackerRepoUrlSetting
    {
        get => _issueTrackerRepoUrlSetting;
        set
        {
            if (SetProperty(ref _issueTrackerRepoUrlSetting, value))
            {
                OnPropertyChanged(nameof(HasConfiguredGitHubRepo));
                OpenGitHubIssueCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsIssuePanelVisible { get => _isIssuePanelVisible; set => SetProperty(ref _isIssuePanelVisible, value); }

    public bool MaskSensitiveDataForIssue
    {
        get => _maskSensitiveDataForIssue;
        set
        {
            if (SetProperty(ref _maskSensitiveDataForIssue, value) && IsIssuePanelVisible)
            {
                GenerateMaskedIssueReport(openPanel: true);
            }
        }
    }

    public string CustomRedactionTermsInput { get => _customRedactionTermsInput; set => SetProperty(ref _customRedactionTermsInput, value); }
    public string IssueOperatorSummary { get => _issueOperatorSummary; set => SetProperty(ref _issueOperatorSummary, value); }
    public string MaskedIssuePreviewText { get => _maskedIssuePreviewText; private set => SetProperty(ref _maskedIssuePreviewText, value); }
    public string MaskedIssuePrivacyBadge { get => _maskedIssuePrivacyBadge; private set => SetProperty(ref _maskedIssuePrivacyBadge, value); }

    public string LogSearchQuery
    {
        get => _logSearchQuery;
        set { if (SetProperty(ref _logSearchQuery, value)) ApplyLogFilter(); }
    }

    public LocalizedEnumOption<LogSeverityFilter> SelectedLogSeverityFilterOption
    {
        get => _selectedLogSeverityFilterOption;
        set { if (value is not null && SetProperty(ref _selectedLogSeverityFilterOption, value)) ApplyLogFilter(); }
    }

    private void ApplyLogFilter()
    {
        FilteredLogRows.Clear();
        var query = LogSearchQuery.Trim();
        var severity = _selectedLogSeverityFilterOption?.Value ?? LogSeverityFilter.All;

        foreach (var row in LogRows)
        {
            var sevOk = severity switch
            {
                LogSeverityFilter.Info => row.Severity.Equals("Bilgi", StringComparison.OrdinalIgnoreCase)
                    || row.Severity.Equals("Info", StringComparison.OrdinalIgnoreCase),
                LogSeverityFilter.Warning => row.Severity.Equals("Uyarı", StringComparison.OrdinalIgnoreCase)
                    || row.Severity.Equals("Warning", StringComparison.OrdinalIgnoreCase),
                LogSeverityFilter.Error => row.Severity.Equals("Hata", StringComparison.OrdinalIgnoreCase)
                    || row.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase),
                _ => true
            };

            if (!sevOk) continue;

            var queryOk = string.IsNullOrWhiteSpace(query)
                || SearchText.Matches(row.Message, query)
                || SearchText.Matches(row.Operation, query)
                || SearchText.Matches(row.PackageId, query);

            if (queryOk) FilteredLogRows.Add(row);
        }
    }

    private void ClearLogs()
    {
        LogRows.Clear();
        FilteredLogRows.Clear();
        ShowToast(IsTurkish ? "Loglar Temizlendi" : "Logs Cleared", IsTurkish ? "Oturum günlük görünümü temizlendi (diskteki log dosyaları korunur)." : "In-memory log view cleared (log files on disk remain intact).", isError: false);
    }

    private void OpenLogsFolder() => OpenFolderInExplorer(_settings.LogsDirectory);

    // ==================== PORTABLE CONFIGURATION BUNDLE (.rbundle.json) ====================

    private async Task ExportConfigBundleAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Yapılandırma Paketi Dışa Aktarma")) return;

        var dialog = new SaveFileDialog
        {
            Title = IsTurkish ? "Taşınabilir Yapılandırma Paketini Kaydet" : "Export Portable Configuration Bundle",
            Filter = "RolloutBay Paketi (*.rbundle.json)|*.rbundle.json|JSON (*.json)|*.json",
            FileName = $"rolloutbay-config-{DateTimeOffset.Now:yyyyMMdd-HHmm}.rbundle.json"
        };

        if (dialog.ShowDialog() != true) return;

        SyncSettingsFromFields();
        var (currentCatalog, currentProfiles) = StoredCatalogAndSets();

        await ConfigurationBundleService.ExportAsync(
            dialog.FileName,
            currentCatalog,
            currentProfiles,
            _settings,
            note: $"Exported from RolloutBay {AppVersionNumber}",
            appVersion: AppVersionNumber).ConfigureAwait(true);

        var msg = IsTurkish
            ? $"'{Path.GetFileName(dialog.FileName)}' kaydedildi ({currentCatalog.Packages.Count} yazılım, {currentProfiles.Profiles.Count} paket)."
            : $"Exported '{Path.GetFileName(dialog.FileName)}' ({currentCatalog.Packages.Count} apps, {currentProfiles.Profiles.Count} sets).";
        StatusBannerText = msg;
        ShowToast(IsTurkish ? "Yapılandırma Yedeklendi" : "Configuration Exported", msg, isError: false);
        AppendUiLog("Bilgi", "PaketDışaAktar", "-", msg);
    }

    private async Task ImportConfigBundleAsync(bool replaceExisting)
    {
        if (!EnsureAdminUnlockedForMutation("Yapılandırma Paketi İçe Aktarma")) return;

        var dialog = new OpenFileDialog
        {
            Title = IsTurkish ? "Taşınabilir Yapılandırma Paketini Seçin" : "Select Portable Configuration Bundle",
            Filter = "RolloutBay Paketi (*.rbundle.json;*.json)|*.rbundle.json;*.json"
        };

        if (dialog.ShowDialog() != true) return;

        var importResult = await ConfigurationBundleService.ImportAsync(dialog.FileName).ConfigureAwait(true);
        if (!importResult.Succeeded || importResult.Payload is null)
        {
            ShowToast(IsTurkish ? "Paket Doğrulanamadı" : "Invalid Bundle", IsTurkish ? importResult.Message : importResult.MessageEn ?? importResult.Message, isError: true);
            AppendUiLog("Hata", "PaketİçeAktar", "-", importResult.Message);
            return;
        }

        if (replaceExisting)
        {
            var confirm = MessageBox.Show(
                IsTurkish
                    ? $"'{Path.GetFileName(dialog.FileName)}' içindeki {importResult.Payload.SoftwareCatalog.Packages.Count} yazılım ve {importResult.Payload.ProfileCatalog.Profiles.Count} paket mevcut kataloğunuzun ve profillerinizin ÜZERİNE YAZILSIN MI?\n\n(Bu işlem cihazdaki kurulu programları silmez; yalnızca RolloutBay yapılandırmasını değiştirir.)"
                    : $"REPLACE your current catalog and sets with {importResult.Payload.SoftwareCatalog.Packages.Count} app(s) and {importResult.Payload.ProfileCatalog.Profiles.Count} profile(s) from '{Path.GetFileName(dialog.FileName)}'?\n\n(Installed Windows apps are unaffected.)",
                IsTurkish ? "Yapılandırmanın Üzerine Yaz" : "Replace Configuration",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }

        var (existingCatalog, existingProfiles) = StoredCatalogAndSets();

        var merged = ConfigurationBundleService.Merge(
            existingCatalog,
            existingProfiles,
            importResult.Payload.SoftwareCatalog,
            importResult.Payload.ProfileCatalog,
            replaceExisting);

        var replacePackages = ConfirmReplacing(
            merged.KeptDifferent.Select(d => $"• {d.DisplayName} ({d.PackageId}): {FieldNames(d.Fields)}").ToList(),
            "Settings.BundleReplace");
        var replaceSets = ConfirmReplacing(
            merged.KeptDifferentSets.Select(d => $"• {d.Existing.Name} ({d.Existing.Id}): {FieldNames(d.Fields)}").ToList(),
            "Settings.BundleReplaceSets");
        if (replacePackages || replaceSets)
        {
            merged = ConfigurationBundleService.Merge(
                existingCatalog,
                existingProfiles,
                importResult.Payload.SoftwareCatalog,
                importResult.Payload.ProfileCatalog,
                replaceExisting,
                replacePackages ? merged.KeptDifferent.Select(d => d.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase) : null,
                replaceSets ? merged.KeptDifferentSets.Select(d => d.Existing.Id).ToHashSet(StringComparer.OrdinalIgnoreCase) : null);
        }

        await LoadCatalogAndProfilesIntoUiAsync(merged.MergedCatalog, merged.MergedProfiles, isOnDisk: false).ConfigureAwait(true);
        try
        {
            await PersistAllProtectedOrPlaintextAsync(saveCatalog: true, saveProfiles: true, saveSettings: false).ConfigureAwait(true);
        }
        catch
        {
            await LoadCatalogAndProfilesIntoUiAsync(existingCatalog, existingProfiles, isOnDisk: false).ConfigureAwait(true);
            throw;
        }

        var msg = replaceExisting
            ? (IsTurkish
                ? $"Yapılandırma yüklendi: {merged.MergedCatalog.Packages.Count} yazılım, {merged.MergedProfiles.Profiles.Count} paket."
                : $"Configuration replaced: {merged.MergedCatalog.Packages.Count} apps, {merged.MergedProfiles.Profiles.Count} sets.")
            : (IsTurkish
                ? $"Birleştirildi: +{merged.AddedPackages} yeni / {merged.UpdatedPackages} güncellenen yazılım, +{merged.AddedProfiles} yeni / {merged.UpdatedProfiles} güncellenen paket."
                : $"Merged: +{merged.AddedPackages} added / {merged.UpdatedPackages} updated apps, +{merged.AddedProfiles} added / {merged.UpdatedProfiles} updated sets.");

        StatusBannerText = msg;
        ShowToast(IsTurkish ? "Yapılandırma İçe Aktarıldı" : "Configuration Imported", msg, isError: false);
        AppendUiLog("Bilgi", "PaketİçeAktar", "-", msg);
    }

    private string FieldNames(IReadOnlyList<string> fields) => string.Join(", ", fields.Select(field => L[field]));

    private bool ConfirmReplacing(List<string> lines, string textKey, bool suggested = false, bool isLogged = true)
    {
        if (lines.Count == 0) return false;

        const int MaxShown = 12; // More lines would push the buttons off a small screen.
        if (isLogged) AppendUiLog("Uyarı", "PaketİçeAktar", "-", string.Join(" ", lines));

        var shown = string.Join("\n", lines.Take(MaxShown));
        if (lines.Count > MaxShown)
        {
            shown += "\n" + string.Format(CultureInfo.CurrentCulture, L[$"{textKey}More"], lines.Count - MaxShown);
        }

        return MessageBox.Show(
            string.Format(CultureInfo.CurrentCulture, L[$"{textKey}Question"], shown),
            L[$"{textKey}Title"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            suggested ? MessageBoxResult.Yes : MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    // ==================== FOLDER BROWSERS FOR SETTINGS ====================

    private void BrowseSourceFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = IsTurkish ? "Kurulum Dosyalarının Bulunduğu Klasörü Seçin" : "Select Installer Files Folder"
        };

        if (dialog.ShowDialog() == true)
        {
            SourcePathSetting = dialog.FolderName;
            FolderImportCopyTargetPath = dialog.FolderName;
            if (ScanLocalSourceCommand.CanExecute(null))
            {
                ScanLocalSourceCommand.Execute(null);
            }
        }
    }

    private void BrowseCacheFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = IsTurkish ? "İndirme ve Önbellek Klasörünü Seçin" : "Select Download & Cache Folder"
        };

        if (dialog.ShowDialog() == true)
        {
            CachePathSetting = dialog.FolderName;
        }
    }

    private void OpenFolderInExplorer(string path)
    {
        try
        {
            var resolved = ResolveDataPath(string.IsNullOrWhiteSpace(path) ? "installers" : path);
            Directory.CreateDirectory(resolved);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{resolved}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ShowToast(IsTurkish ? "Klasör Açılamadı" : "Cannot Open Folder", ex.Message, isError: true);
        }
    }

    private async Task SaveSettingsAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Ayarları Kaydetme")) return;
        SyncSettingsFromFields();
        await PersistAllProtectedOrPlaintextAsync(saveCatalog: false, saveProfiles: false, saveSettings: true).ConfigureAwait(true);
        await ScanLocalSourcesAsync().ConfigureAwait(true);
        ShowToast(
            IsTurkish ? "Ayarlar Kaydedildi" : "Settings Saved",
            IsAdminLockEnabled
                ? (IsTurkish ? "Tüm ayarlar şifreli kasaya kaydedildi ve dijital olarak imzalandı." : "All settings encrypted and signed.")
                : (IsTurkish ? "Tüm yapılandırma ayarları güvenle kaydedildi." : "All settings saved safely."),
            isError: false);
        AppendUiLog("Bilgi", "Ayarlar", "-", "Yapılandırma ayarları kaydedildi.");
    }

    private void SyncSettingsFromFields()
    {
        _settings.Language = SelectedLanguage;
        _settings.DefaultInstallMode = SelectedInstallMode;
        _settings.DefaultUpdatePolicy = DefaultUpdatePolicy;
        _settings.TargetInstallDrive = SelectedTargetDrive?.DriveRoot ?? @"C:\";
        _settings.AllowCautionTargetDrive = AllowCautionDriveConfirmation;
        _settings.LocalCacheDirectory = ResolveDataPath(string.IsNullOrWhiteSpace(CachePathSetting) ? "installers" : CachePathSetting);
        _settings.IssueTrackerRepoUrl = IssueTrackerRepoUrlSetting.Trim();
        _settings.RequireSha256Verification = RequireSha256Setting;
        _settings.RequireAuthenticodeSignature = RequireAuthenticodeSetting;
        _settings.AllowOnlineFallback = AllowOnlineFallbackSetting;
        _settings.EnableWinGetFallback = EnableWinGetSetting;
        _settings.Theme = ThemePreference.ToString();

        var resolvedSource = ResolveDataPath(string.IsNullOrWhiteSpace(SourcePathSetting) ? "installers" : SourcePathSetting);
        if (_settings.SourceLocations.Count == 0)
        {
            _settings.SourceLocations.Add(new SourceLocationConfig { Name = "Birincil Kaynak", Path = resolvedSource, Priority = 1, Enabled = true });
        }
        else
        {
            _settings.SourceLocations[0].Path = resolvedSource;
        }
    }

    // ==================== MASKED DIAGNOSTICS / GITHUB ISSUE ====================

    private void GenerateMaskedIssueReport(bool openPanel)
    {
        var customTerms = CustomRedactionTermsInput
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var ctx = new DiagnosticSanitizationContext(
            MachineName: EnvironmentInfo.MachineName,
            UserName: System.Environment.UserName,
            UserDomainName: System.Environment.UserDomainName,
            CustomRedactionTerms: customTerms);

        var logItems = LogRows
            .Select(r => new DiagnosticLogItem(r.Timestamp, r.Severity, r.Operation, r.PackageId, r.Message))
            .ToList();

        var report = DiagnosticSanitizer.BuildGitHubIssueReport(
            EnvironmentInfo,
            AppVersionNumber,
            SelectedInstallModeOption.Label,
            logItems,
            IssueOperatorSummary,
            ctx,
            maskSensitiveData: MaskSensitiveDataForIssue,
            issueTrackerRepoUrl: IssueTrackerRepoUrlSetting);

        _lastGeneratedIssueReport = report;
        MaskedIssuePreviewText = report.MarkdownBody;
        MaskedIssuePrivacyBadge = MaskSensitiveDataForIssue
            ? $"Gizlilik Korumalı: {report.TotalRedactionsCount} hassas veri maskelendi ({(report.RedactedCategories.Count > 0 ? string.Join(", ", report.RedactedCategories) : "Temiz")})."
            : "Uyarı: Kişisel/kurum maskelemesi kapatıldı (yalnızca parola/token maskeli).";

        if (openPanel) IsIssuePanelVisible = true;
    }

    private void CopyMaskedIssueToClipboard()
    {
        if (_lastGeneratedIssueReport is null || string.IsNullOrWhiteSpace(MaskedIssuePreviewText))
        {
            GenerateMaskedIssueReport(openPanel: true);
        }

        try
        {
            Clipboard.SetText(MaskedIssuePreviewText);
            ShowToast(IsTurkish ? "Panoya Kopyalandı" : "Copied to Clipboard", IsTurkish ? "Maskelenmiş teşhis raporu panoya kopyalandı." : "Masked diagnostics copied to clipboard.", isError: false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            ShowToast(IsTurkish ? "Kopyalanamadı" : "Copy Failed", ex.Message, isError: true);
        }
    }

    private void OpenGitHubIssueInBrowser()
    {
        if (!HasConfiguredGitHubRepo)
        {
            ShowToast(
                IsTurkish ? "Depo Yapılandırılmadı" : "Repository Not Configured",
                IsTurkish ? "GitHub deposu henüz yapılandırılmadı. Raporu .md olarak kaydedebilir veya kopyalayabilirsiniz." : "Configure a GitHub repository in Settings first, or save the masked .md report locally.",
                isError: true);
            return;
        }

        GenerateMaskedIssueReport(openPanel: true);
        if (_lastGeneratedIssueReport?.GitHubNewIssueUrl is null) return;

        CopyMaskedIssueToClipboard();
        OpenSafeExternalUrl(_lastGeneratedIssueReport.GitHubNewIssueUrl);
    }

    private async Task SaveMaskedIssueFileAsync()
    {
        GenerateMaskedIssueReport(openPanel: true);
        var dialog = new SaveFileDialog
        {
            Title = IsTurkish ? "Maskelenmiş Teşhis Raporunu Kaydet" : "Save Masked Diagnostics Report",
            Filter = "Markdown Raporu (*.md)|*.md|Metin Dosyası (*.txt)|*.txt",
            FileName = $"rolloutbay-masked-diagnostics-{DateTimeOffset.Now:yyyyMMdd-HHmm}.md"
        };

        if (dialog.ShowDialog() != true) return;

        await File.WriteAllTextAsync(dialog.FileName, MaskedIssuePreviewText).ConfigureAwait(true);
        ShowToast(
            IsTurkish ? "Rapor Kaydedildi" : "Report Saved",
            IsTurkish ? $"Maskelenmiş teşhis dosyası kaydedildi: {Path.GetFileName(dialog.FileName)}" : $"Saved masked diagnostics: {Path.GetFileName(dialog.FileName)}",
            isError: false);
    }
}
