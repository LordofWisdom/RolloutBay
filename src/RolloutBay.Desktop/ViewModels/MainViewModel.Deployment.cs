using System.Diagnostics;
using System.IO;
using System.Windows;
using RolloutBay.Application.Deployment;
using RolloutBay.Application.Reporting;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public DriveOptionViewModel? SelectedTargetDrive
    {
        get => _selectedTargetDrive;
        set
        {
            if (SetProperty(ref _selectedTargetDrive, value))
            {
                if (value is not null) _settings.TargetInstallDrive = value.DriveRoot;
                AllowCautionDriveConfirmation = false;
                OnPropertyChanged(nameof(IsSelectedDriveBlocked));
                OnPropertyChanged(nameof(IsSelectedDriveCaution));
                OnPropertyChanged(nameof(DriveQuestion));
                OnPropertyChanged(nameof(SelectedDriveSafetyTitle));
                OnPropertyChanged(nameof(SelectedDriveSafetyDetails));
                if (SelectedNavIndex == AppPage.Setup && _isSetupChosen && SelectedPackageCount > 0)
                {
                    EvaluatePreFlightQuietly();
                }
            }
        }
    }

    public bool AllowCautionDriveConfirmation
    {
        get => _allowCautionDriveConfirmation;
        set
        {
            if (SetProperty(ref _allowCautionDriveConfirmation, value))
            {
                _settings.AllowCautionTargetDrive = value;
                if (SelectedNavIndex == AppPage.Setup && _isSetupChosen && SelectedPackageCount > 0)
                {
                    EvaluatePreFlightQuietly();
                }
            }
        }
    }

    public bool IsSelectedDriveBlocked => SelectedTargetDrive?.IsBlocked == true;
    public bool IsSelectedDriveCaution => SelectedTargetDrive?.RequiresRiskConfirmation == true;
    public string DriveQuestion => L[SelectedTargetDrive?.Assessment.IsOnlyLowOnSpace == true ? "PreFlight.LowSpaceConfirm" : "PreFlight.CautionConfirm"];
    public string SelectedDriveSafetyTitle => SelectedTargetDrive is null
        ? (IsTurkish ? "Hedef disk seçilmedi" : "No target drive selected")
        : $"{SelectedTargetDrive.DriveRoot} — {SelectedTargetDrive.BadgeText}";
    public string SelectedDriveSafetyDetails => SelectedTargetDrive is null ? string.Empty : "• " + SelectedTargetDrive.FindingsText;

    public bool HasPreFlightRun
    {
        get => _hasPreFlightRun;
        private set
        {
            if (SetProperty(ref _hasPreFlightRun, value))
            {
            }
        }
    }

    public bool PreFlightCanProceed
    {
        get => _preFlightCanProceed;
        private set
        {
            if (SetProperty(ref _preFlightCanProceed, value))
            {
            }
        }
    }

    public InstallSessionSummary? LastSessionSummary
    {
        get => _lastSessionSummary;
        private set
        {
            if (SetProperty(ref _lastSessionSummary, value))
            {
                NotifyOutcomeCountsChanged();
                ExportReportsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public SessionHistoryItem? SelectedHistoryItem
    {
        get => _selectedHistoryItem;
        set
        {
            if (SetProperty(ref _selectedHistoryItem, value) && value is not null)
            {
                LoadHistorySessionIntoView(value);
            }
        }
    }

    public bool HasDeploymentHistory => DeploymentHistory.Count > 0;

    public string LastExportedReportNotice
    {
        get => _lastExportedReportNotice;
        private set => SetProperty(ref _lastExportedReportNotice, value);
    }

    public int SucceededCount => LiveOutcomeRows.Count > 0
        ? LiveOutcomeRows.Count(r => r.IsSucceeded)
        : (LastSessionSummary?.SucceededCount ?? 0);
    public int SkippedCount => LiveOutcomeRows.Count > 0
        ? LiveOutcomeRows.Count(r => r.IsSkipped)
        : (LastSessionSummary?.SkippedCount ?? 0);
    public int FailedCount => LiveOutcomeRows.Count > 0
        ? LiveOutcomeRows.Count(r => r.IsFailed)
        : (LastSessionSummary?.FailedCount ?? 0);
    public int StoppedCount => LiveOutcomeRows.Count > 0
        ? LiveOutcomeRows.Count(r => r.Model.Status == InstallStatus.Cancelled)
        : (LastSessionSummary?.CancelledCount ?? 0);
    public bool HasStopped => StoppedCount > 0;
    public int UninstalledCount => LiveOutcomeRows.Count(r => r.IsUninstalled);

    private void NotifyOutcomeCountsChanged()
    {
        OnPropertyChanged(nameof(SucceededCount));
        OnPropertyChanged(nameof(SkippedCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(StoppedCount));
        OnPropertyChanged(nameof(HasStopped));
        OnPropertyChanged(nameof(UninstalledCount));
    }

    private void LoadAvailableDrives()
    {
        ShowDrives(_driveSafetyAnalyzer.InspectAllDrives());
    }

    /// <summary>The user may have freed space since the drives were last read.</summary>
    private async Task RefreshDrivesAsync()
    {
        var chosen = SelectedTargetDrive?.DriveRoot;
        var assessments = await Task.Run(() => _driveSafetyAnalyzer.InspectAllDrives()).ConfigureAwait(true);
        ShowDrives(assessments, chosen);
    }

    private void ShowDrives(IEnumerable<DriveSafetyAssessment> assessments, string? chosen = null)
    {
        AvailableDrives.Clear();
        foreach (var assessment in assessments)
        {
            var vm = new DriveOptionViewModel(assessment);
            vm.SetCulture(IsTurkish);
            AvailableDrives.Add(vm);
        }

        SelectedTargetDrive = AvailableDrives.FirstOrDefault(d => string.Equals(d.DriveRoot, chosen, StringComparison.OrdinalIgnoreCase))
            ?? AvailableDrives.FirstOrDefault(d => d.SafetyLevel == DriveSafetyLevel.SafeRecommended)
            ?? AvailableDrives.FirstOrDefault(d => d.IsSafe)
            ?? AvailableDrives.FirstOrDefault();
    }

    private void ResetToSafeSystemDrive()
    {
        var safeDrive = AvailableDrives.FirstOrDefault(d => d.SafetyLevel == DriveSafetyLevel.SafeRecommended)
            ?? AvailableDrives.FirstOrDefault(d => d.IsSafe);
        if (safeDrive is not null)
        {
            SelectedTargetDrive = safeDrive;
            ShowToast(
                IsTurkish ? "Güvenli Disk Seçildi" : "Safe Drive Selected",
                IsTurkish ? $"Hedef disk güvenli Windows sistem diskine ({safeDrive.DriveRoot}) döndürüldü." : $"Switched target drive back to safe system drive ({safeDrive.DriveRoot}).",
                isError: false);
        }
    }

    private bool CanStartDeployment()
    {
        return SelectedPackageCount > 0 && CanUseTargetDrive();
    }

    private bool CanUseTargetDrive()
    {
        if (IsBusy || IsAdminCryptoBusy || IsSecurityTamperDetected) return false;

        if (SelectedTargetDrive is not null)
        {
            if (SelectedTargetDrive.IsBlocked) return false;
            if (SelectedTargetDrive.RequiresRiskConfirmation && !AllowCautionDriveConfirmation) return false;
        }

        return true;
    }

    private void RunPreFlightCheck()
    {
        ChooseCurrentSelection();
        AppendUiLog("Bilgi", "PreFlight", "-", $"Kurulum hazırlığı kontrol edildi: {(PreFlightCanProceed ? "Hazır" : "Engellendi")}, Seçili: {SelectedPackageCount}, Hedef Disk: {_settings.TargetInstallDrive}.");
    }

    public string SetupSourceText
    {
        get => _setupSourceText;
        private set => SetProperty(ref _setupSourceText, value);
    }

    private string _setupSourceText = string.Empty;

    private IReadOnlyList<PackageDefinition> InChosenLanguage(IReadOnlyList<PackageDefinition> packages) =>
        InstallerLanguage.Apply(packages, EffectiveSoftwareLanguage, _settings, SelectedInstallMode);

    private void EvaluatePreFlightQuietly()
    {
        SyncSettingsFromFields();
        var selectedVms = AllPackages.Where(p => p.IsSelected).ToList();
        var selectedIds = selectedVms.Select(p => p.Id).ToList();

        PreFlightRows.Clear();
        PreFlightSystemRows.Clear();
        SetupSourceText = string.Empty;

        if (selectedIds.Count == 0)
        {
            if (SelectedTargetDrive is not null)
            {
                var a = SelectedTargetDrive.Assessment;
                var passed = a.SafetyLevel is DriveSafetyLevel.SafeRecommended or DriveSafetyLevel.SecondaryAllowed
                    || (a.SafetyLevel == DriveSafetyLevel.Caution && AllowCautionDriveConfirmation);
                var item = new PreFlightCheckItem("TargetDriveSafety", passed, false, SelectedTargetDrive.SummaryReason);
                var row = BuildLocalizedPreFlightRow(item);
                PreFlightRows.Add(row);
                PreFlightSystemRows.Add(row);
            }

            PreFlightCanProceed = false;
            HasPreFlightRun = true;
            RebuildSetupRows();
            return;
        }

        using var downloader = new SecureHttpDownloader();
        var workerExePath = Path.Combine(AppContext.BaseDirectory, "RolloutBay.Worker.exe");
        var service = new PreFlightCheckService(_environmentProvider, downloader, _driveSafetyAnalyzer, workerExePath);
        var currentCatalogPackages = InChosenLanguage(AllPackages.Select(p => p.Model).ToList());
        // An app that is already installed is skipped later, so a missing file for it must not block the others.
        var idsToCheck = selectedVms.Where(p => !p.IsDetectedInstalled).Select(p => p.Id).ToList();
        var report = service.Evaluate(currentCatalogPackages, idsToCheck, _settings, SelectedInstallMode);

        foreach (var item in report.Items)
        {
            var row = BuildLocalizedPreFlightRow(item);
            PreFlightRows.Add(row);

            if (string.IsNullOrWhiteSpace(item.PackageId))
            {
                PreFlightSystemRows.Add(row);
            }
        }

        SetupSourceText = _setupTexts.Sources(
            report.Items.Count(i => i.Origin == InstallerOrigin.InstallerFolder),
            report.Items.Count(i => i.Origin == InstallerOrigin.Internet));
        PreFlightCanProceed = report.CanProceed;
        HasPreFlightRun = true;
        RebuildSetupRows();
    }

    private PreFlightRowViewModel BuildLocalizedPreFlightRow(PreFlightCheckItem item)
    {
        var title = item.CheckName switch
        {
            "DependencyGraph" => IsTurkish ? "Kurulum Sırası" : "Install Order",
            "TargetDriveSafety" => IsTurkish ? "Hedef Disk Güvenliği" : "Target Drive Safety",
            "TargetDriveSpace" => IsTurkish ? "Hedef Disk Alanı" : "Target Drive Space",
            "ElevatedWorker" => IsTurkish ? "Yükseltilmiş Kurulum Motoru" : "Elevated Worker",
            "SourceAvailability" => IsTurkish ? "Kurulum Kaynağı" : "Installer Source",
            "Compatibility" => IsTurkish ? "Sistem Uyumluluğu" : "OS Compatibility",
            _ => item.CheckName
        };

        string targetName;
        if (string.IsNullOrWhiteSpace(item.PackageId))
        {
            targetName = IsTurkish ? "Sistem Geneli" : "System-Wide";
        }
        else
        {
            var pkg = AllPackages.FirstOrDefault(p => string.Equals(p.Id, item.PackageId, StringComparison.OrdinalIgnoreCase));
            targetName = pkg?.DisplayName ?? item.PackageId;
        }

        var statusLabel = item.IsWarningOnly
            ? (IsTurkish ? "Uyarı" : "Warning")
            : item.Passed
                ? (IsTurkish ? "Hazır" : "Ready")
                : (IsTurkish ? "Engel" : "Blocked");

        return new PreFlightRowViewModel(item, title, targetName, statusLabel);
    }

    private OutcomeRowViewModel BuildLocalizedOutcomeRow(InstallOutcome outcome)
    {
        var statusLabel = outcome.Status switch
        {
            InstallStatus.Succeeded => IsTurkish ? "Başarılı" : "Succeeded",
            InstallStatus.SucceededRebootRequired => IsTurkish ? "Başarılı (Yeniden Başlatma)" : "Succeeded (Reboot)",
            InstallStatus.SkippedAlreadyInstalled => IsTurkish ? "Zaten Kurulu" : "Already Installed",
            InstallStatus.SkippedDependencyFailed => IsTurkish ? "Ön Koşul Atlandı" : "Prerequisite Failed",
            InstallStatus.SkippedIncompatible => IsTurkish ? "Sistem Uyumsuz" : "Incompatible",
            InstallStatus.Cancelled => IsTurkish ? "İptal Edildi" : "Cancelled",
            InstallStatus.Failed => IsTurkish ? "Başarısız" : "Failed",
            _ => outcome.Status.ToString()
        };

        var msg = LocalizeOutcomeMessage(outcome);
        var canUninstall = outcome.Status is InstallStatus.Succeeded
            or InstallStatus.SucceededRebootRequired
            or InstallStatus.SkippedAlreadyInstalled;
        return new OutcomeRowViewModel(outcome, statusLabel, msg, canUninstall);
    }

    private string LocalizeOutcomeMessage(InstallOutcome outcome)
    {
        if (!IsTurkish) return outcome.Message;

        if (outcome.ErrorCategory == ErrorCategory.PostVerificationFailed)
        {
            return $"Kurulum süreci sonlandı (çıkış kodu {outcome.ExitCode}) ancak Windows Programlar listesinde (appwiz.cpl) kurulum doğrulanamadı.";
        }

        return outcome.Status switch
        {
            InstallStatus.Succeeded =>
                $"Kurulum başarıyla tamamlandı ve doğrulandı (çıkış kodu: {outcome.ExitCode ?? 0}).",
            InstallStatus.SucceededRebootRequired =>
                $"Kurulum tamamlandı — değişikliklerin geçerli olması için yeniden başlatma önerilir (çıkış kodu: {outcome.ExitCode ?? 3010}).",
            InstallStatus.SkippedAlreadyInstalled =>
                "Yazılım bu cihazda zaten kurulu olduğu için tekrar kurulmadan atlandı.",
            InstallStatus.SkippedDependencyFailed =>
                "Gerekli ön koşul yazılım kurulamadığı için bu paket atlandı.",
            InstallStatus.SkippedIncompatible =>
                "Yazılım mevcut Windows sürümü veya mimarisiyle uyumlu olmadığı için atlandı.",
            InstallStatus.Cancelled when outcome.ErrorCategory == ErrorCategory.ElevationDenied =>
                "Yönetici yetkisi (UAC) onayı verilmediği için kurulmadı.",
            InstallStatus.Cancelled when outcome.Message == CancelledOutcomes.WhileRunningMessage =>
                "Kurulum sürerken durduruldu. Yazılım yarım kurulmuş olabilir; durumunu denetleyip gerekirse yeniden kurun.",
            InstallStatus.Cancelled when outcome.Message == CancelledOutcomes.UnknownStateMessage =>
                "İptal sırasında yönetici bileşeniyle bağlantı koptu. Yazılımın kurulup kurulmadığını denetleyin.",
            InstallStatus.Cancelled when outcome.Message == CancelledOutcomes.NotStartedMessage =>
                "Oturum iptal edildiği için kurulum hiç başlatılmadı.",
            InstallStatus.Cancelled =>
                "Kurulum iptal edildi.",
            _ => LocalizeErrorText(outcome.Message)
        };
    }

    private string LocalizeErrorText(string raw)
    {
        if (!IsTurkish || string.IsNullOrWhiteSpace(raw)) return raw;

        if (raw.Contains("not enough free disk space", StringComparison.OrdinalIgnoreCase))
            return "Diskte yeterli boş alan yok.";
        if (raw.Contains("being used by another process", StringComparison.OrdinalIgnoreCase))
            return "Bir dosya başka bir program tarafından kullanılıyor. Eski RolloutBay açıksa kapatın.";
        if (raw.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "İşlem zaman aşımına uğradı ve süreç ağacı güvenli şekilde sonlandırıldı.";
        if (raw.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) && raw.Contains("failed", StringComparison.OrdinalIgnoreCase))
            return "Dosya bütünlüğü (SHA-256) doğrulaması başarısız oldu.";
        if (raw.Contains("was revoked", StringComparison.OrdinalIgnoreCase))
            return "Dosyayı imzalayan sertifika iptal edilmiş veya artık güvenilir değil. Dosya bu yüzden kurulmadı; üreticinin güncel dosyasını kullanın.";
        if (raw.Contains("data that the signature does not cover", StringComparison.OrdinalIgnoreCase))
            return "Dosyada, dijital imzanın kapsamadığı ek veri var. Dosyaya güveniyorsanız Yazılım Kataloğu'nda SHA-256 değerini tanımlayın.";
        if (raw.Contains("is not the application that was confirmed", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("does not name exactly which installed application", StringComparison.OrdinalIgnoreCase))
            return "Kaldırılacak yazılım, onayladığınız yazılımla eşleşmedi; hiçbir şey kaldırılmadı. Listeyi yenileyip yeniden deneyin.";
        if (raw.Contains("Authenticode", StringComparison.OrdinalIgnoreCase))
            return "Dosyanın dijital imzası doğrulanamadı. Dosyaya güveniyorsanız Yazılım Kataloğu'nda SHA-256 değerini tanımlayın.";
        if (raw.Contains("Unverifiable installer", StringComparison.OrdinalIgnoreCase))
            return "Dosya doğrulanamadı: SHA-256 değeri tanımlı değil ve imza denetimi kapalı.";
        if (raw.Contains("Offline installer not found", StringComparison.OrdinalIgnoreCase))
            return "Yerel veya NAS kaynağında kurulum dosyası bulunamadı; seçili ayarlar internetten indirmeye izin vermiyor.";
        if (raw.Contains("no installer for the selected install scope", StringComparison.OrdinalIgnoreCase))
            return "WinGet'te bu kurulum türüne veya bu bilgisayara uygun kurulum dosyası yok. Yazılımı katalogdan çıkarıp yeniden eklemeyi deneyin.";
        if (raw.Contains(InstallOutcome.WinGetMissingMessage, StringComparison.OrdinalIgnoreCase))
            return "WinGet, yönetici hesabında bulunamadı. Microsoft Store'dan Uygulama Yükleyicisi'ni kurun veya güncelleyin.";
        if (raw.Contains("ended without reporting a result", StringComparison.OrdinalIgnoreCase))
            return "Yönetici yetkili kurulum bileşeni sonuç bildirmeden kapandı. Yazılımın kurulup kurulmadığını denetleyin.";
        if (raw.Contains("Elevated worker failure", StringComparison.OrdinalIgnoreCase))
            return "Yönetici yetkili kurulum bileşeniyle bağlantı kurulamadı veya kesildi. Ayrıntılar günlük kaydında.";
        if (raw.Contains("Forbidden MSI install argument", StringComparison.OrdinalIgnoreCase))
            return "MSI parametresi güvenlik nedeniyle reddedildi. Yalnızca sessiz kurulum ve ÖZELLİK=değer parametreleri kullanılabilir; günlük dosyası, TRANSFORMS, PATCH ve Program Files dışındaki kurulum klasörleri desteklenmez.";
        if (raw.Contains("larger than the allowed size", StringComparison.OrdinalIgnoreCase))
            return "İndirme, izin verilen boyuttan büyük olduğu için durduruldu.";
        if (raw.Contains("Detection file path is not allowed", StringComparison.OrdinalIgnoreCase))
            return "Kurulu mu denetimi yapılamadı: yalnızca yerel sürücülerdeki ve bilinen Windows klasörlerindeki dosyalara bakılabilir.";
        if (raw.Contains("could not be prepared", StringComparison.OrdinalIgnoreCase))
            return "Kurulum dosyası hazırlanamadı. Dosyanın kilitli olmadığını ve ağ klasörüne erişilebildiğini denetleyin.";
        if (raw.Contains("must not be uninstalled with administrator rights", StringComparison.OrdinalIgnoreCase))
            return "Yalnızca bu kullanıcıya kurulu yazılım, güvenlik nedeniyle yönetici yetkisiyle kaldırılmadı.";
        if (raw.Contains("can be replaced by standard users", StringComparison.OrdinalIgnoreCase))
            return "Kaldırma programı yönetici olmayan kullanıcılarca değiştirilebildiği için yönetici yetkisiyle çalıştırılmadı. Yazılımı Windows Ayarları > Uygulamalar üzerinden kaldırabilirsiniz.";
        if (raw.Contains("allowlist", StringComparison.OrdinalIgnoreCase))
            return "İndirme adresi güvenlik domain izin listesi tarafından engellendi.";
        if (raw.Contains("Source installer file not found", StringComparison.OrdinalIgnoreCase))
            return "Kurulum dosyası belirlenen kaynak klasörde bulunamadı.";
        if (raw.Contains("UAC", StringComparison.OrdinalIgnoreCase) || raw.Contains("canceled by the user", StringComparison.OrdinalIgnoreCase))
            return "Yönetici yetkisi (UAC) onayı kullanıcı tarafından iptal edildi.";

        return raw;
    }

    private async Task StartDeploymentAsync()
    {
        if (!CanStartDeployment())
        {
            ShowToast(IsTurkish ? "Kurulum Başlatılamadı" : "Cannot Start", IsTurkish ? "Hedef disk güvenli değil veya seçili yazılım yok." : "Target drive is unsafe or no packages are selected.", isError: true);
            return;
        }

        EvaluatePreFlightQuietly();
        // The screen explains the reason.
        if (!PreFlightCanProceed) return;

        await RunDeploymentAsync(
            AllPackages.Where(p => p.IsSelected).Select(p => p.Id).ToList(),
            AllPackages.Select(p => p.Model).ToList()).ConfigureAwait(true);
    }

    private async Task RunDeploymentAsync(List<string> selectedIds, IReadOnlyList<PackageDefinition> catalogPackages)
    {
        if (selectedIds.Count == 0) return;

        SyncSettingsFromFields();
        catalogPackages = InChosenLanguage(catalogPackages);
        BeginSetupRun(selectedIds, catalogPackages);

        IsDeploying = true;
        _deploymentStartedUtc = DateTimeOffset.UtcNow;
        DeploymentElapsedText = "00:00";
        _deploymentElapsedTimer?.Start();
        ProgressPercent = 5;
        RebootRecommended = false;
        LiveOutcomeRows.Clear();
        StatusBannerText = IsTurkish
            ? $"{selectedIds.Count} yazılım hazırlanıyor..."
            : $"Preparing {selectedIds.Count} app(s)...";
        SelectedNavIndex = AppPage.Setup;
        RefreshSetup();

        _deploymentCts?.Dispose();
        _deploymentCts = new CancellationTokenSource();

        var logsDir = ResolveDataPath(_settings.LogsDirectory);
        var workerExePath = Path.Combine(AppContext.BaseDirectory, "RolloutBay.Worker.exe");

        string? failure = null;
        try
        {
            using var logger = new JsonlStructuredLogger(logsDir);
            using var downloader = new SecureHttpDownloader();
            var adapterFactory = InstallerAdapterFactory.CreateDefault(
                // Started "as administrator", this process needs the same protection as the worker.
                wingetExecutable: EnvironmentInfo.IsElevated ? WinGetLocator.FindProtectedExecutable() : "winget.exe");
            var privilegeExecutor = new ElevatedWorkerPrivilegeExecutor(workerExePath);

            var orchestrator = new DeploymentOrchestrator(
                _environmentProvider,
                _softwareDetector,
                new SourceSyncService(),
                downloader,
                privilegeExecutor,
                new Sha256IntegrityVerifier(),
                new AuthenticodeVerifier(),
                sessionId => new StagingManager(sessionId, enforceAdminOnlyAcl: EnvironmentInfo.IsElevated),
                adapterFactory.Resolve,
                logger);

            var completedCount = 0;
            var totalSelected = Math.Max(selectedIds.Count, 1);

            var progress = new Progress<InstallOutcome>(outcome =>
            {
                var row = BuildLocalizedOutcomeRow(outcome);
                LiveOutcomeRows.Add(row);
                OnSetupOutcome(outcome);
                completedCount++;
                ProgressPercent = Math.Min(100.0, (double)completedCount / totalSelected * 100.0);
                StatusBannerText = IsTurkish
                    ? $"{completedCount} / {totalSelected} tamamlandı — Son: {outcome.PackageName} ({row.StatusLabel})"
                    : $"{completedCount} / {totalSelected} completed — Last: {outcome.PackageName} ({row.StatusLabel})";
                AppendUiLog(outcome.Status == InstallStatus.Failed ? "Hata" : "Bilgi", "Kurulum", outcome.PackageId, $"{row.StatusLabel}: {row.Message}");
            });

            var activity = new Progress<InstallActivity>(OnSetupActivity);
            var installMode = SelectedInstallMode;
            var cancellationToken = _deploymentCts.Token;
            // Registry checks, network shares and the UAC prompt block, so they must not run on the UI thread.
            var summary = await Task.Run(() => orchestrator.ExecuteSessionAsync(
                catalogPackages,
                selectedIds,
                _settings,
                installMode,
                progress,
                activity,
                cancellationToken)).ConfigureAwait(true);

            LastSessionSummary = summary;
            RebootRecommended = summary.RebootRecommended;
            var wasCancelled = _deploymentCts.IsCancellationRequested;
            ProgressPercent = 100;
            StatusBannerText = _localization.GetString(wasCancelled ? "Status.Cancelled" : "Status.Completed");

            try
            {
                var reportsDir = ResolveWritableFolder(_settings.ReportsDirectory);
                var autoSaved = await SessionReportBuilder
                    .WriteAllFormatsAsync(summary, reportsDir, SelectedLanguage)
                    .ConfigureAwait(true);
                _lastGeneratedHtmlReportPath = autoSaved.HtmlPath;
                LastExportedReportNotice = IsTurkish ? $"Otomatik kaydedildi: {autoSaved.HtmlPath}" : $"Auto-saved: {autoSaved.HtmlPath}";
                OpenHtmlReportCommand.RaiseCanExecuteChanged();
                await LoadDeploymentHistoryAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppendUiLog("Uyarı", "RaporOtoKayıt", "-", ex.Message);
            }

            await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
            await ScanLocalSourcesAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            failure = CancelledOutcomes.UnknownStateMessage;
            StatusBannerText = _localization.GetString("Status.Cancelled");
            ShowToast(IsTurkish ? "Oturum İptal Edildi" : "Session Cancelled", IsTurkish ? "Kurulum operatör tarafından güvenli şekilde durduruldu." : "Deployment safely cancelled.", isError: true);
            AppendUiLog("Uyarı", "İptal", "-", "Kurulum operatör tarafından güvenli şekilde iptal edildi.");
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            var errMsg = LocalizeErrorText(ex.Message);
            StatusBannerText = $"Hata: {errMsg}";
            ShowToast(IsTurkish ? "Kurulum Hatası" : "Deployment Error", errMsg, isError: true);
            AppendUiLog("Hata", "OturumHatası", "-", errMsg);
        }
        finally
        {
            _deploymentElapsedTimer?.Stop();
            IsDeploying = false;
            EndSetupRun(failure);
        }
    }

    public void CancelDeployment()
    {
        _updatesCts?.Cancel();
        if (_deploymentCts is null || _deploymentCts.IsCancellationRequested) return;

        _stopRequested = true;
        RefreshSetup();
        StatusBannerText = IsTurkish ? "Kurulum durduruluyor, sonuçlar toplanıyor..." : "Stopping the installation and collecting results...";
        _deploymentCts.Cancel();
    }

    private async Task UninstallSoftwareFromDeviceAsync(object? parameter)
    {
        if (IsBusy) return;
        if (!CanUninstallApps)
        {
            OpenUnlockModal(pendingNavIndex: SelectedNavIndex);
            ShowToast(
                IsTurkish ? "Kaldırma Kısıtlı" : "Uninstall Restricted",
                IsTurkish
                    ? "Kilitli modda cihazdan yazılım kaldırma yönetici tarafından kısıtlanmıştır. Yönetici kilidini açın."
                    : "Uninstalling software is restricted in Locked Mode. Unlock Admin Lock first.",
                isError: true);
            return;
        }

        var pkgVm = parameter as PackageItemViewModel;
        var outcomeRow = parameter as OutcomeRowViewModel;
        var targetPackage = pkgVm?.Model;

        if (targetPackage is null && outcomeRow is not null)
        {
            pkgVm = AllPackages.FirstOrDefault(p => string.Equals(p.Id, outcomeRow.PackageId, StringComparison.OrdinalIgnoreCase));
            targetPackage = pkgVm?.Model ?? new PackageDefinition
            {
                Id = outcomeRow.PackageId,
                DisplayName = outcomeRow.PackageName,
                Version = outcomeRow.Model.Version,
                Detection = new DetectionRule
                {
                    Type = DetectionType.RegistryUninstall,
                    Target = InstalledSoftwareDetector.NormalizeDisplayNameForLookup(outcomeRow.PackageName) + "*"
                }
            };
        }

        if (targetPackage is null) return;

        var installedApp = await Task.Run(() => InstalledSoftwareDetector.FindInstalledApplicationByPackage(targetPackage)).ConfigureAwait(true);
        if (installedApp is null)
        {
            if (pkgVm is not null)
            {
                pkgVm.IsDetectedInstalled = false;
                pkgVm.DetectedVersion = "-";
            }

            MarkOutcomeRowsUninstalled(
                targetPackage.Id,
                IsTurkish ? "Cihazdan Kaldırıldı" : "Uninstalled",
                IsTurkish
                    ? "Yazılım bu bilgisayarda artık kurulu değil (kaldırıldığı doğrulandı)."
                    : "Software is no longer installed on this device (verified).");
            ForgetSetupResultOf([targetPackage.Id]);

            ShowToast(
                IsTurkish ? "Yazılım Kurulu Değil" : "Not Installed",
                IsTurkish ? $"'{targetPackage.DisplayName}' bu bilgisayarda kurulu görünmüyor; durum güncellendi." : $"'{targetPackage.DisplayName}' is not installed on this device; status refreshed.",
                isError: false);
            return;
        }

        var confirm = MessageBox.Show(
            IsTurkish
                ? $"'{installedApp.NameForUser(targetPackage)}' ({installedApp.DisplayVersion ?? targetPackage.Version}) bu bilgisayardan tamamen kaldırılsın mı?{(installedApp.OfficeProduct is null ? "" : "\n\nOffice bütün dilleriyle birlikte kaldırılır.")}\n\nWindows onay isteyebilir."
                : $"Uninstall '{installedApp.NameForUser(targetPackage)}' ({installedApp.DisplayVersion ?? targetPackage.Version}) from this computer?{(installedApp.OfficeProduct is null ? "" : "\n\nOffice is removed in all its languages.")}\n\nWindows may ask for your approval.",
            IsTurkish ? "Yazılımı Bilgisayardan Kaldır" : "Uninstall Software",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsUninstalling = true;
        StatusBannerText = IsTurkish ? $"Kaldırılıyor: {targetPackage.DisplayName}..." : $"Uninstalling: {targetPackage.DisplayName}...";

        try
        {
            InstallOutcome outcome;
            if (installedApp.IsPerUser || EnvironmentInfo.IsElevated)
            {
                var uninstallService = new SoftwareUninstallService(new ProcessJobRunner(), allowPerUserRecords: !EnvironmentInfo.IsElevated);
                outcome = await uninstallService.UninstallPackageAsync(targetPackage, installedApp.Identity).ConfigureAwait(true);
            }
            else
            {
                var workerExePath = Path.Combine(AppContext.BaseDirectory, "RolloutBay.Worker.exe");
                var executor = new ElevatedWorkerPrivilegeExecutor(workerExePath);

                var outcomes = await executor.ExecuteElevatedUninstallBatchAsync(
                    Guid.NewGuid(),
                    [targetPackage],
                    installedApp.Identity is { } identity ? new Dictionary<string, string> { [targetPackage.Id] = identity } : []).ConfigureAwait(true);

                outcome = outcomes.Count > 0 ? outcomes[0] : new InstallOutcome(
                    targetPackage.Id, targetPackage.DisplayName, targetPackage.Version,
                    InstallStatus.Failed, InstallMode.OfflineOnly, null,
                    ErrorCategory.InstallerError, "Kaldırma sonucu alınamadı.", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            }

            await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);

            if (outcome.Status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired)
            {
                var statusLabel = IsTurkish ? "Cihazdan Kaldırıldı" : "Uninstalled";
                var rowMsg = IsTurkish
                    ? "Yazılım bu bilgisayardan başarıyla kaldırıldı ve doğrulandı."
                    : "Software was successfully uninstalled from this device and verified.";
                MarkOutcomeRowsUninstalled(targetPackage.Id, statusLabel, rowMsg);
                ForgetSetupResultOf([targetPackage.Id]);

                var toastMsg = IsTurkish
                    ? $"'{targetPackage.DisplayName}' bilgisayardan başarıyla kaldırıldı ve doğrulandı."
                    : $"'{targetPackage.DisplayName}' was uninstalled and verified.";
                if (outcome.Status == InstallStatus.SucceededRebootRequired)
                    toastMsg += IsTurkish ? " Tamamlamak için bilgisayarı yeniden başlatın." : " Restart the computer to finish.";
                StatusBannerText = toastMsg;
                ShowToast(statusLabel, toastMsg, isError: false);
                AppendUiLog("Bilgi", "Kaldırma", targetPackage.Id, toastMsg);
            }
            else if (outcome.Status == InstallStatus.Cancelled)
            {
                var msg = IsTurkish ? "Kaldırma işlemi yönetici (UAC) ekranında iptal edildi." : "Uninstall was cancelled at the UAC prompt.";
                StatusBannerText = msg;
                ShowToast(IsTurkish ? "Kaldırma İptal Edildi" : "Uninstall Cancelled", msg, isError: true);
                AppendUiLog("Uyarı", "Kaldırma", targetPackage.Id, msg);
            }
            else
            {
                var err = LocalizeErrorText(outcome.Message);
                StatusBannerText = err;
                ShowToast(IsTurkish ? "Kaldırma Başarısız" : "Uninstall Failed", err, isError: true);
                AppendUiLog("Hata", "Kaldırma", targetPackage.Id, err);
            }

            if (HasPreFlightRun) EvaluatePreFlightQuietly();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            var err = LocalizeErrorText(ex.Message);
            StatusBannerText = err;
            ShowToast(IsTurkish ? "Kaldırma Hatası" : "Uninstall Error", err, isError: true);
            AppendUiLog("Hata", "Kaldırma", targetPackage.Id, err);
        }
        finally
        {
            IsUninstalling = false;
        }
    }

    private async Task ScanInstalledSoftwareQuietAsync()
    {
        var snapshot = AllPackages.ToList();
        var results = await Task.Run(() =>
        {
            var map = new Dictionary<string, SoftwareDetectionResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in snapshot)
            {
                map[item.Id] = _softwareDetector.DetectPackage(item.Model);
            }

            return map;
        }).ConfigureAwait(true);

        var removed = new List<string>();
        foreach (var item in AllPackages)
        {
            if (results.TryGetValue(item.Id, out var res))
            {
                var wasPreviouslyInstalled = item.IsDetectedInstalled;
                item.IsDetectedInstalled = res.IsInstalled;
                item.DetectedVersion = res.DetectedVersion ?? "-";
                if (wasPreviouslyInstalled && !res.IsInstalled)
                {
                    removed.Add(item.Id);
                    MarkOutcomeRowsUninstalled(
                        item.Id,
                        IsTurkish ? "Cihazdan Kaldırıldı" : "Uninstalled",
                        IsTurkish
                            ? "Yazılım cihazdan kaldırıldığı için durum otomatik güncellendi."
                            : "Status updated automatically because the software is no longer installed.");
                }
            }
        }

        OnPropertyChanged(nameof(InstalledPackageCount));
        ForgetSetupResultOf(removed);
    }

    private void MarkOutcomeRowsUninstalled(string packageId, string statusLabel, string rowMessage)
    {
        var changed = false;
        foreach (var row in LiveOutcomeRows)
        {
            if (string.Equals(row.PackageId, packageId, StringComparison.OrdinalIgnoreCase)
                && (row.IsSucceeded || row.CanUninstall))
            {
                row.MarkUninstalled(statusLabel, rowMessage);
                changed = true;
            }
        }

        if (changed)
        {
            NotifyOutcomeCountsChanged();
        }
    }

    private async Task ScanInstalledSoftwareAsync()
    {
        StatusBannerText = IsTurkish ? "Kurulu yazılımlar taranıyor..." : "Scanning installed software...";
        await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
        StatusBannerText = _localization.GetString("Status.Ready");
        ShowToast(
            IsTurkish ? "Tarama Tamamlandı" : "Scan Complete",
            IsTurkish ? $"Bu bilgisayarda {InstalledPackageCount} katalog yazılımı kurulu tespit edildi." : $"Detected {InstalledPackageCount} installed catalog app(s) on this PC.",
            isError: false);
        AppendUiLog("Bilgi", "KuruluTarama", "-", $"Yerel kurulu yazılım taraması tamamlandı ({InstalledPackageCount} kurulu).");
    }

    private async Task ExportReportsAsync()
    {
        if (LastSessionSummary is null) return;

        var reportsDir = ResolveWritableFolder(_settings.ReportsDirectory);
        var generated = await SessionReportBuilder
            .WriteAllFormatsAsync(LastSessionSummary, reportsDir, SelectedLanguage)
            .ConfigureAwait(true);
        _lastGeneratedHtmlReportPath = generated.HtmlPath;
        OpenHtmlReportCommand.RaiseCanExecuteChanged();
        await LoadDeploymentHistoryAsync().ConfigureAwait(true);
        LastExportedReportNotice = IsTurkish ? $"Kaydedildi: {generated.HtmlPath}" : $"Saved: {generated.HtmlPath}";
        ShowToast(
            IsTurkish ? "Raporlar Oluşturuldu" : "Reports Exported",
            IsTurkish ? $"JSON, Markdown ve HTML raporları '{reportsDir}' klasörüne kaydedildi." : $"JSON, Markdown and HTML reports saved to '{reportsDir}'.",
            isError: false,
            L["Action.OpenHtmlReport"],
            OpenSelectedHtmlReport);
        AppendUiLog("Bilgi", "Rapor", "-", $"Raporlar '{reportsDir}' klasörüne aktarıldı.");
    }

    private async Task LoadDeploymentHistoryAsync()
    {
        var reportsDir = ResolveDataPath(_settings.ReportsDirectory);
        var items = await SessionReportBuilder.LoadHistoryAsync(reportsDir, maxItems: 30).ConfigureAwait(true);
        // The list of a set that employees may not see must not appear here either.
        if (IsAdminLockedMode) items = SessionReportBuilder.OnlyWithApps(items, AllPackages.Select(p => p.Id));
        DeploymentHistory.Clear();
        foreach (var item in items)
        {
            DeploymentHistory.Add(item);
        }

        OnPropertyChanged(nameof(HasDeploymentHistory));

        if (LastSessionSummary is null && DeploymentHistory.Count > 0)
        {
            _selectedHistoryItem = DeploymentHistory[0];
            OnPropertyChanged(nameof(SelectedHistoryItem));
            LoadHistorySessionIntoView(DeploymentHistory[0]);
        }
        else if (DeploymentHistory.FirstOrDefault(h => h.Summary.SessionId == LastSessionSummary?.SessionId) is { } current)
        {
            // The new list holds new objects: without this the finished session would be shown but not marked.
            _selectedHistoryItem = current;
            OnPropertyChanged(nameof(SelectedHistoryItem));
        }
    }

    private void ClearDeploymentHistory()
    {
        DeploymentHistory.Clear();
        LiveOutcomeRows.Clear();
        LastSessionSummary = null;
        RebootRecommended = false;
        _selectedHistoryItem = null;
        _lastGeneratedHtmlReportPath = null;
        LastExportedReportNotice = string.Empty;
        OnPropertyChanged(nameof(SelectedHistoryItem));
        OnPropertyChanged(nameof(HasDeploymentHistory));
        OpenHtmlReportCommand.RaiseCanExecuteChanged();
        NotifyOutcomeCountsChanged();
    }

    private void LoadHistorySessionIntoView(SessionHistoryItem history)
    {
        LastSessionSummary = history.Summary;
        RebootRecommended = history.Summary.RebootRecommended;
        _lastGeneratedHtmlReportPath = history.HtmlPath;
        OpenHtmlReportCommand.RaiseCanExecuteChanged();

        LiveOutcomeRows.Clear();
        foreach (var outcome in history.Summary.Outcomes)
        {
            LiveOutcomeRows.Add(BuildLocalizedOutcomeRow(outcome));
        }

        LastExportedReportNotice = history.HtmlPath is not null
            ? (IsTurkish ? $"Oturum raporu: {history.HtmlPath}" : $"Session report: {history.HtmlPath}")
            : (IsTurkish ? $"Oturum kaydı: {history.JsonPath}" : $"Session record: {history.JsonPath}");
        NotifyOutcomeCountsChanged();
    }

    private void OpenSelectedHtmlReport()
    {
        if (string.IsNullOrWhiteSpace(_lastGeneratedHtmlReportPath) || !File.Exists(_lastGeneratedHtmlReportPath))
        {
            ShowToast(IsTurkish ? "HTML Raporu Bulunamadı" : "HTML Report Not Found", IsTurkish ? "Önce 'Raporları Kaydet' ile HTML raporu oluşturun." : "Export reports first to generate the HTML report.", isError: true);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_lastGeneratedHtmlReportPath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowToast(IsTurkish ? "Rapor Açılamadı" : "Cannot Open Report", ex.Message, isError: true);
        }
    }

    private void OpenReportsFolder() => OpenFolderInExplorer(_settings.ReportsDirectory);
}
