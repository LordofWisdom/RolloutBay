using RolloutBay.Application.Deployment;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Setup;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Desktop.ViewModels;

public sealed class IdleTimeoutOption : ObservableObject
{
    private string _label;

    public int Minutes { get; }

    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    public IdleTimeoutOption(int minutes, string label)
    {
        Minutes = minutes;
        _label = label;
    }

    public override string ToString() => Label;
}

public sealed partial class MainViewModel
{
    private static readonly JsonSerializerOptions VaultSettingsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private AdminLockService _adminLockService = null!;
    private DispatcherTimer? _idleAutoLockTimer;

    private AdminLockState _adminLockState = AdminLockState.Disabled;
    private AdminLockRules _adminLockRules = new();
    private bool _isSecurityTamperDetected;
    private string _securityTamperMessage = string.Empty;

    // Granular rule toggles (bound in Settings -> Admin Lock card)
    private bool _ruleLockDepartments = true;
    private bool _ruleLockCatalog = true;
    private bool _ruleLockSettings = true;
    private bool _ruleLockDiagnostics = true;
    private bool _ruleBlockUninstall = true;
    private bool _ruleHideWorkflowNotes = true;
    private bool _ruleLockInstallMode = true;
    private IdleTimeoutOption _selectedIdleTimeoutOption = null!;

    // Per-profile visibility toggle in Department Profile Editor
    private bool _editProfileVisibleInLockedMode = true;

    // Modal Unlock / Recovery Overlay state (passwords are NEVER stored in VM properties!)
    private bool _isUnlockModalOpen;
    private bool _isRecoveryModeInModal;
    private bool _isAdminCryptoBusy;
    private string _unlockErrorMessage = string.Empty;
    private string _recoveryKeyInput = string.Empty;
    private int _pendingNavIndexAfterUnlock = -1;

    // One-time Recovery Key reveal banner (cleared explicitly by admin or on lock)
    private string _oneTimeRecoveryKey = string.Empty;

    // Live passphrase strength preview (computed transiently without retaining the password)
    private int _passphraseStrengthScore;
    private string _passphraseStrengthLabel = "Girilmedi";
    private string _passphraseStrengthFeedback = "En az 8 karakterli, harf ve rakam/sembol içeren güçlü bir parola girin.";

    public System.Collections.ObjectModel.ObservableCollection<IdleTimeoutOption> IdleTimeoutOptions { get; } = [];

    public RelayCommand TopBarAdminLockActionCommand { get; private set; } = null!;
    public RelayCommand OpenUnlockModalCommand { get; private set; } = null!;
    public RelayCommand CloseUnlockModalCommand { get; private set; } = null!;
    public RelayCommand ToggleRecoveryModeCommand { get; private set; } = null!;
    public AsyncRelayCommand LockAdminSessionCommand { get; private set; } = null!;
    public RelayCommand CopyRecoveryKeyCommand { get; private set; } = null!;
    public RelayCommand DismissRecoveryKeyBannerCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveAdminLockRulesCommand { get; private set; } = null!;

    private void InitializeAdminLockSubsystem()
    {
        _adminLockService = new AdminLockService(_folders.DataRoot);

        IdleTimeoutOptions.Add(new IdleTimeoutOption(5, "5 dakika"));
        IdleTimeoutOptions.Add(new IdleTimeoutOption(10, "10 dakika (Önerilen)"));
        IdleTimeoutOptions.Add(new IdleTimeoutOption(15, "15 dakika"));
        IdleTimeoutOptions.Add(new IdleTimeoutOption(30, "30 dakika"));
        IdleTimeoutOptions.Add(new IdleTimeoutOption(0, "Kapalı (Manuel Kilitle)"));
        _selectedIdleTimeoutOption = IdleTimeoutOptions[1];

        TopBarAdminLockActionCommand = new RelayCommand(ExecuteTopBarAdminLockAction, () => !IsDeploying);
        OpenUnlockModalCommand = new RelayCommand(() => OpenUnlockModal(pendingNavIndex: SelectedNavIndex));
        CloseUnlockModalCommand = new RelayCommand(CloseUnlockModal);
        ToggleRecoveryModeCommand = new RelayCommand(() =>
        {
            IsRecoveryModeInModal = !IsRecoveryModeInModal;
            UnlockErrorMessage = string.Empty;
            ResetPassphraseStrengthPreview();
        });
        LockAdminSessionCommand = new AsyncRelayCommand(LockByUserAsync, () => IsAdminUnlocked && !IsBusy, HandleUnexpectedCommandException);
        CopyRecoveryKeyCommand = new RelayCommand(CopyOneTimeRecoveryKey);
        DismissRecoveryKeyBannerCommand = new RelayCommand(() => OneTimeRecoveryKey = string.Empty);
        SaveAdminLockRulesCommand = new AsyncRelayCommand(SaveAdminLockRulesAsync, () => IsAdminUnlocked && !IsBusy && !IsAdminCryptoBusy, HandleUnexpectedCommandException);

        if (System.Windows.Application.Current is not null)
        {
            _idleAutoLockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _idleAutoLockTimer.Tick += (_, _) =>
            {
                if (IsAdminUnlocked && !IsBusy && !IsAdminCryptoBusy && _adminLockService.CheckIdleAutoLock())
                {
                    _ = LockAdminSessionAsync(isIdleTimeout: true);
                }

                LockIdleSets();
            };
            _idleAutoLockTimer.Start();
        }
    }

    public void RecordUserInteractionForAdminSession()
    {
        _lastInteraction = DateTimeOffset.UtcNow;
        if (IsAdminUnlocked)
        {
            _adminLockService.RecordAdminActivity();
        }
    }

    // ==================== ADMIN LOCK OBSERVABLE PROPERTIES ====================

    public AdminLockState AdminLockState
    {
        get => _adminLockState;
        private set
        {
            if (SetProperty(ref _adminLockState, value))
            {
                NotifyAdminLockPropertiesChanged();
            }
        }
    }

    public bool IsAdminLockEnabled => AdminLockState is AdminLockState.Locked or AdminLockState.Unlocked or AdminLockState.TamperDetected;
    public bool IsAdminLockDisabled => AdminLockState == AdminLockState.Disabled;
    public bool IsAdminUnlocked => AdminLockState == AdminLockState.Unlocked;
    /// <summary>The folder holds the reports of every session, also of those that a locked computer leaves out.</summary>
    public bool ShowReportsFolder => !IsAdminLockedMode;
    public bool IsAdminLockedMode => AdminLockState is AdminLockState.Locked or AdminLockState.TamperDetected;

    public bool IsSecurityTamperDetected
    {
        get => _isSecurityTamperDetected;
        private set
        {
            if (SetProperty(ref _isSecurityTamperDetected, value))
            {
                RefreshSetup();
            }
        }
    }

    public string SecurityTamperMessage
    {
        get => _securityTamperMessage;
        private set => SetProperty(ref _securityTamperMessage, value);
    }

    public bool IsDepartmentsTabLocked => IsAdminLockedMode && _adminLockRules.LockDepartmentProfiles;
    public bool IsCatalogTabLocked => IsAdminLockedMode && _adminLockRules.LockSoftwareCatalog;
    public bool IsLogsTabLocked => IsAdminLockedMode && _adminLockRules.LockRawDiagnostics;
    public bool IsSettingsTabLocked => IsAdminLockedMode && _adminLockRules.LockSettings;

    public bool CanAccessDepartmentsTab => !IsDepartmentsTabLocked;
    public bool CanAccessCatalogTab => !IsCatalogTabLocked;
    public bool CanAccessLogsTab => !IsLogsTabLocked;
    public bool CanAccessSettingsTab => !IsSettingsTabLocked;

    public bool CanModifyPreFlightQueue => !IsCatalogTabLocked;
    public bool CanChangeInstallMode => !(IsAdminLockedMode && _adminLockRules.LockInstallModeSelector);
    public bool CanUninstallApps => !(IsAdminLockedMode && _adminLockRules.BlockUninstallWhenLocked);

    /// <summary>The menu entry says what a click does.</summary>
    public string AdminLockPillText => AdminLockState switch
    {
        AdminLockState.TamperDetected or AdminLockState.Locked => IsTurkish ? "Yönetici girişi" : "Administrator sign-in",
        AdminLockState.Unlocked => IsTurkish ? "Yönetimi şimdi kilitle" : "Lock management now",
        _ => IsTurkish ? "Yönetim kilidini kur" : "Set up the management lock"
    };

    /// <summary>Setting up the lock is a task of the administrator and is not offered on the setup screen.</summary>
    public bool ShowLockEntry => AdminLockState != AdminLockState.Disabled || IsManagementOpen;

    public string AdminLockStatusBadgeText => AdminLockState switch
    {
        AdminLockState.TamperDetected => IsTurkish ? "Müdahale Tespit Edildi (Fail-Closed)" : "Tamper Detected (Fail-Closed)",
        AdminLockState.Locked => IsTurkish ? "Aktif · Kilitli (AES-256-GCM + ECDSA P-256)" : "Active · Locked (AES-256-GCM + ECDSA P-256)",
        AdminLockState.Unlocked => IsTurkish ? "Aktif · Yönetici Oturumu Açık" : "Active · Admin Session Unlocked",
        _ => IsTurkish ? "Kapalı (Varsayılan)" : "Off (Default)"
    };

    public bool RuleLockDepartments { get => _ruleLockDepartments; set => SetProperty(ref _ruleLockDepartments, value); }
    public bool RuleLockCatalog { get => _ruleLockCatalog; set => SetProperty(ref _ruleLockCatalog, value); }
    public bool RuleLockSettings { get => _ruleLockSettings; set => SetProperty(ref _ruleLockSettings, value); }
    public bool RuleLockDiagnostics { get => _ruleLockDiagnostics; set => SetProperty(ref _ruleLockDiagnostics, value); }
    public bool RuleBlockUninstall { get => _ruleBlockUninstall; set => SetProperty(ref _ruleBlockUninstall, value); }
    public bool RuleHideWorkflowNotes { get => _ruleHideWorkflowNotes; set => SetProperty(ref _ruleHideWorkflowNotes, value); }
    public bool RuleLockInstallMode { get => _ruleLockInstallMode; set => SetProperty(ref _ruleLockInstallMode, value); }

    public IdleTimeoutOption SelectedIdleTimeoutOption
    {
        get => _selectedIdleTimeoutOption;
        set { if (value is not null) SetProperty(ref _selectedIdleTimeoutOption, value); }
    }

    public bool IsUnlockModalOpen
    {
        get => _isUnlockModalOpen;
        private set => SetProperty(ref _isUnlockModalOpen, value);
    }

    public bool IsRecoveryModeInModal
    {
        get => _isRecoveryModeInModal;
        private set
        {
            if (SetProperty(ref _isRecoveryModeInModal, value))
            {
                OnPropertyChanged(nameof(IsPassphraseModeInModal));
                OnPropertyChanged(nameof(ToggleRecoveryModeLabel));
            }
        }
    }

    public bool IsPassphraseModeInModal => !IsRecoveryModeInModal;

    public string ToggleRecoveryModeLabel => IsRecoveryModeInModal
        ? (IsTurkish ? "← Yönetici Parolası ile Girişe Dön" : "← Back to Admin Passphrase")
        : (IsTurkish ? "Parolamı Unuttum · Kurtarma Anahtarı Kullan" : "Forgot Passphrase · Use Recovery Key");

    public bool IsAdminCryptoBusy
    {
        get => _isAdminCryptoBusy;
        private set
        {
            if (SetProperty(ref _isAdminCryptoBusy, value))
            {
                SaveAdminLockRulesCommand.RaiseCanExecuteChanged();
                SetupPrimaryCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public string UnlockErrorMessage
    {
        get => _unlockErrorMessage;
        private set
        {
            if (SetProperty(ref _unlockErrorMessage, value))
            {
                OnPropertyChanged(nameof(HasUnlockError));
            }
        }
    }

    public bool HasUnlockError => !string.IsNullOrWhiteSpace(UnlockErrorMessage);

    public string RecoveryKeyInput
    {
        get => _recoveryKeyInput;
        set => SetProperty(ref _recoveryKeyInput, value);
    }

    public string OneTimeRecoveryKey
    {
        get => _oneTimeRecoveryKey;
        private set
        {
            if (SetProperty(ref _oneTimeRecoveryKey, value))
            {
                OnPropertyChanged(nameof(HasOneTimeRecoveryKey));
            }
        }
    }

    public bool HasOneTimeRecoveryKey => !string.IsNullOrWhiteSpace(OneTimeRecoveryKey);

    public int PassphraseStrengthScore
    {
        get => _passphraseStrengthScore;
        private set
        {
            if (SetProperty(ref _passphraseStrengthScore, value))
            {
                OnPropertyChanged(nameof(PassphraseStrengthPercent));
            }
        }
    }

    public double PassphraseStrengthPercent => PassphraseStrengthScore * 25.0;

    public string PassphraseStrengthLabel
    {
        get => _passphraseStrengthLabel;
        private set => SetProperty(ref _passphraseStrengthLabel, value);
    }

    public string PassphraseStrengthFeedback
    {
        get => _passphraseStrengthFeedback;
        private set => SetProperty(ref _passphraseStrengthFeedback, value);
    }

    public void UpdatePassphraseStrengthPreview(string? transientPassphrase)
    {
        var assessment = AdminLockService.EvaluatePassphraseStrength(transientPassphrase);
        PassphraseStrengthScore = assessment.Score;
        PassphraseStrengthLabel = IsTurkish ? assessment.RatingLabelTr : assessment.RatingLabelEn;
        PassphraseStrengthFeedback = IsTurkish ? assessment.FeedbackTr : assessment.FeedbackEn;
    }

    public void ResetPassphraseStrengthPreview()
    {
        UpdatePassphraseStrengthPreview(string.Empty);
    }

    // ==================== RBAC ENFORCEMENT HELPERS ====================

    private bool EnsureAdminUnlockedForMutation(string operationName)
    {
        if (IsSecurityTamperDetected)
        {
            ShowToast(
                IsTurkish ? "Güvenlik Bütünlüğü Engeli" : "Security Integrity Block",
                SecurityTamperMessage,
                isError: true);
            return false;
        }

        if (IsAdminLockedMode)
        {
            OpenUnlockModal(pendingNavIndex: SelectedNavIndex);
            ShowToast(
                IsTurkish ? "Yönetici Kilidi Aktif" : "Admin Lock Active",
                IsTurkish
                    ? $"'{operationName}' işlemi için önce yönetici parolanızla kilidi açmanız gerekir."
                    : $"Unlock Admin Lock first to perform '{operationName}'.",
                isError: true);
            return false;
        }

        RecordUserInteractionForAdminSession();
        return true;
    }

    private void ExecuteTopBarAdminLockAction()
    {
        switch (AdminLockState)
        {
            case AdminLockState.Disabled:
                SelectedNavIndex = AppPage.Settings;
                SelectedSettingsTabIndex = 2;
                break;
            case AdminLockState.Locked:
            case AdminLockState.TamperDetected:
                OpenUnlockModal(pendingNavIndex: SelectedNavIndex);
                break;
            case AdminLockState.Unlocked:
                if (LockAdminSessionCommand.CanExecute(null))
                {
                    LockAdminSessionCommand.Execute(null);
                }
                break;
        }
    }

    private void OpenUnlockModal(int pendingNavIndex)
    {
        _pendingNavIndexAfterUnlock = pendingNavIndex;
        IsRecoveryModeInModal = false;
        UnlockErrorMessage = string.Empty;
        RecoveryKeyInput = string.Empty;
        ResetPassphraseStrengthPreview();
        IsUnlockModalOpen = true;
    }

    private void CloseUnlockModal()
    {
        IsUnlockModalOpen = false;
        UnlockErrorMessage = string.Empty;
        RecoveryKeyInput = string.Empty;
    }

    private void CopyOneTimeRecoveryKey()
    {
        if (!HasOneTimeRecoveryKey) return;
        try
        {
            Clipboard.SetText(OneTimeRecoveryKey);
            ClearClipboardLater(OneTimeRecoveryKey);
            ShowToast(
                IsTurkish ? "Kurtarma Anahtarı Kopyalandı" : "Recovery Key Copied",
                IsTurkish
                    ? "Acil kurtarma anahtarı panoya kopyalandı. 60 saniye içinde şifre yöneticinize (Bitwarden/KeePass) yapıştırın; sonra pano temizlenir."
                    : "Emergency recovery key copied. Paste it into your IT password vault within 60 seconds; the clipboard is cleared after that.",
                isError: false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            ShowToast(IsTurkish ? "Kopyalanamadı" : "Could not copy", ex.Message, isError: true);
        }
    }

    private static void ClearClipboardLater(string key)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        timer.Tick += (_, _) =>
        {
            try
            {
                // Something else that was copied in the meantime stays.
                if (Clipboard.GetText() == key) Clipboard.Clear();
                timer.Stop();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // Another program is using the clipboard; the timer tries again.
                timer.Interval = TimeSpan.FromSeconds(1);
            }
        };
        timer.Start();
    }

    // ==================== STARTUP & VAULT LOAD ====================

    /// <summary>
    /// Handles locked / tamper-detected startup cleanly before any untrusted plaintext files are read.
    /// Returns true if startup was handled by Admin Lock (locked or tamper fail-closed).
    /// </summary>
    private async Task<bool> TryInitializeFromAdminLockAsync()
    {
        var status = _adminLockService.GetStatus();
        ApplyAdminLockStatus(status);

        if (status.State == AdminLockState.Disabled)
        {
            return false;
        }

        if (status.IsTamperDetected)
        {
            ApplyTamperFailClosedState(status.TamperReason ?? "Yapılandırma bütünlüğü doğrulanamadı.");
            return true;
        }

        // Enabled & Locked: verify ECDSA P-256 signature on public kiosk bundle WITHOUT passphrase
        var (ok, bundle, error) = await _adminLockService.LoadVerifiedKioskBundleAsync().ConfigureAwait(true);
        if (!ok || bundle is null)
        {
            ApplyTamperFailClosedState(error ?? "İmzalı kilitli paket (ECDSA P-256) doğrulanamadı.");
            return true;
        }

        await ApplyVerifiedKioskBundleToUiAsync(bundle).ConfigureAwait(true);
        AppendUiLog("Bilgi", "YöneticiKilidi", "-", $"Kilitli mod başlatıldı (ECDSA P-256 doğrulandı · {AllProfiles.Count} onaylı paket).");
        ReportOldImportedPaths(bundle.RuntimeSettingsJson, bundle.ApprovedPackages);
        return true;
    }

    private void ApplyTamperFailClosedState(string reason)
    {
        IsSecurityTamperDetected = true;
        reason = LocalizeLockMessage(reason);
        SecurityTamperMessage = reason;
        AdminLockState = AdminLockState.TamperDetected;

        AllPackages.Clear();
        FilteredPackages.Clear();
        AllProfiles.Clear();
        FilteredProfiles.Clear();
        DashboardFilteredProfiles.Clear();
        ResetSetup(chooseSingleSet: false);
        ShowSet(null);
        SelectedPackageForEdit = null;
        SelectedNavIndex = AppPage.Setup;

        StatusBannerText = IsTurkish ? "GÜVENLİK UYARISI: Yapılandırma bütünlüğü bozulmuş!" : "SECURITY ALERT: Configuration integrity compromised!";
        ShowToast(
            IsTurkish ? "Güvenlik Bütünlüğü Uyarısı" : "Security Integrity Alert",
            reason,
            isError: true);
        AppendUiLog("Hata", "BütünlükKoruma", "-", reason);
    }

    private async Task ApplyVerifiedKioskBundleToUiAsync(PublicKioskBundlePayload bundle)
    {
        IsSecurityTamperDetected = false;
        SecurityTamperMessage = string.Empty;
        _adminLockRules = bundle.Rules;
        SyncRuleFieldsFromModel(bundle.Rules);

        var restoredSettings = DeserializeSettingsSafe(MapImportedPaths(bundle.RuntimeSettingsJson));
        ApplySettingsObjectToUi(restoredSettings);

        await LoadCatalogAndProfilesIntoUiAsync(MapImportedPaths(bundle.ApprovedPackages), bundle.VisibleProfiles).ConfigureAwait(true);
        NotifyAdminLockPropertiesChanged();

        if (IsCurrentNavTabLocked())
        {
            SelectedNavIndex = AppPage.Setup;
        }
    }

    private async Task ApplyDecryptedVaultToUiAsync(AdminVaultPayload vault)
    {
        IsSecurityTamperDetected = false;
        SecurityTamperMessage = string.Empty;

        var restoredSettings = DeserializeSettingsSafe(MapImportedPaths(vault.ProtectedSettingsJson));
        ApplySettingsObjectToUi(restoredSettings);

        await LoadCatalogAndProfilesIntoUiAsync(MapImportedPaths(vault.SoftwareCatalog), vault.ProfileCatalog).ConfigureAwait(true);
        NotifyAdminLockPropertiesChanged();
    }

    private async Task LoadCatalogAndProfilesIntoUiAsync(SoftwareCatalog loadedCatalog, DepartmentProfileCatalog loadedProfiles, bool isOnDisk = true)
    {
        var wasLoaded = _isSetupLoaded;
        HideLoadedData();
        if (isOnDisk)
        {
            _readableOnDisk = loadedCatalog.Packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _hasStoredPasswords = loadedProfiles.Profiles.Any(p => p.HasPassword);
            _passwordMarks = SetPassword.MarksOf(loadedProfiles);
        }

        _catalog = new SoftwareCatalog
        {
            SchemaVersion = loadedCatalog.SchemaVersion,
            Packages = InstallerLanguage.WithoutLanguageInNames(loadedCatalog.Packages)
        };
        WinGetCatalogSearchService.AddMissingPackageFamilies(
            _catalog.Packages,
            WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(_folders.OnlineCatalogFile));

        foreach (var pkg in _catalog.Packages) AddPackageViewModel(pkg);

        RebuildCatalogCategories();
        SelectedCategory = AllCategoryValue;
        ApplyCatalogFilter();
        await ScanLocalSourcesAsync().ConfigureAwait(true);
        RefreshOnlineCatalogMembership();
        OnPropertyChanged(nameof(TotalPackageCount));
        OnPropertyChanged(nameof(IsCatalogEmpty));
        OnPropertyChanged(nameof(HasCatalogPackages));

        foreach (var profile in loadedProfiles.Profiles)
        {
            var vm = new DepartmentProfileViewModel(profile.AsStored());
            vm.SetCulture(IsTurkish);
            AllProfiles.Add(vm);
        }

        RefreshProfileSummaries();
        ApplyProfileFilter();
        ApplyDashboardProfileFilter();

        ShowSet(AllProfiles.FirstOrDefault());
        SelectedPackageForEdit = AllPackages.FirstOrDefault();

        if (AllPackages.Count > 0)
        {
            await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
        }

        // Before the first load the caller reports when everything is ready.
        if (wasLoaded)
        {
            OnSetupDataLoaded();
            await LoadDeploymentHistoryAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Loading takes a moment; until then nothing of the previous catalog may be seen or started.</summary>
    private void HideLoadedData()
    {
        _isSetupLoaded = false;
        ForgetSetKeys();
        AllPackages.Clear();
        FilteredPackages.Clear();
        AllProfiles.Clear();
        FilteredProfiles.Clear();
        DashboardFilteredProfiles.Clear();
        ShowSet(null);
        SelectedPackageForEdit = null;
        ResetSetup(chooseSingleSet: false);
    }

    // ==================== ADMIN LOCK ACTIONS (CALLED FROM CODE-BEHIND WITH TRANSIENT PASSWORDS) ====================

    public async Task<bool> EnableAdminLockAsync(string passphrase, string confirmPassphrase)
    {
        if (IsAdminCryptoBusy || TellIfBusy()) return false;

        if (!string.Equals(passphrase, confirmPassphrase, StringComparison.Ordinal))
        {
            ShowToast(
                IsTurkish ? "Parolalar Eşleşmiyor" : "Passphrases Do Not Match",
                IsTurkish ? "Girilen iki yönetici parolası birbiriyle uyuşmuyor." : "The two passphrases do not match.",
                isError: true);
            return false;
        }

        var strength = AdminLockService.EvaluatePassphraseStrength(passphrase);
        if (!strength.IsAcceptable)
        {
            ShowToast(
                IsTurkish ? "Parola Yeterince Güçlü Değil" : "Passphrase Too Weak",
                IsTurkish ? strength.FeedbackTr : strength.FeedbackEn,
                isError: true);
            return false;
        }

        IsAdminCryptoBusy = true;
        try
        {
            SyncSettingsFromFields();
            var rules = BuildRulesFromFields();
            var vault = BuildFullVaultPayload();
            var kiosk = BuildSanitizedKioskPayload(rules);

            var result = await _adminLockService.EnableAsync(passphrase, rules, vault, kiosk).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                ShowToast(IsTurkish ? "Yönetici Kilidi Açılamadı" : "Failed to Enable Admin Lock", result.Message, isError: true);
                return false;
            }

            await WriteLockedPlaintextStubsAsync().ConfigureAwait(true);
            ApplyAdminLockStatus(_adminLockService.GetStatus());
            OneTimeRecoveryKey = result.RecoveryKey ?? string.Empty;
            ResetPassphraseStrengthPreview();

            ShowToast(
                IsTurkish ? "Yönetici Kilidi & Şifreleme Aktif" : "Admin Lock & Encryption Active",
                IsTurkish
                    ? "Yapılandırma AES-256-GCM ile şifrelendi ve ECDSA P-256 ile imzalandı. Aşağıdaki Acil Kurtarma Anahtarını mutlaka kaydedin!"
                    : "Configuration encrypted with AES-256-GCM and signed with ECDSA P-256. Save your Emergency Recovery Key now!",
                isError: false);
            AppendUiLog("Bilgi", "YöneticiKilidi", "-", "Yönetici kilidi ve AES-256-GCM yapılandırma şifrelemesi etkinleştirildi.");
            return true;
        }
        finally
        {
            IsAdminCryptoBusy = false;
        }
    }

    /// <summary>Unlocking loads other packages into the screen; in the middle of a deployment that would lose its results.</summary>
    private bool CanUnlockNow()
    {
        if (IsAdminCryptoBusy) return false;
        if (!IsBusy) return true;
        UnlockErrorMessage = StillBusyText;
        return false;
    }

    private string StillBusyText =>
        IsTurkish ? "Şu anda bir işlem sürüyor. Bitince yeniden deneyin." : "Something is still running. Try again when it has finished.";

    /// <summary>For actions that cannot run now but whose button is not disabled: the click must not go unanswered.</summary>
    private bool TellIfBusy()
    {
        if (!IsBusy) return false;
        ShowToast("RolloutBay", StillBusyText, isError: true);
        return true;
    }

    public async Task<bool> UnlockAdminWithPassphraseAsync(string passphrase)
    {
        if (!CanUnlockNow()) return false;

        IsAdminCryptoBusy = true;
        UnlockErrorMessage = string.Empty;
        try
        {
            var result = await _adminLockService.UnlockWithPassphraseAsync(passphrase).ConfigureAwait(true);
            if (!result.Succeeded || result.Vault is null)
            {
                UnlockErrorMessage = LocalizeLockMessage(result.Message);
                AppendUiLog("Uyarı", "YöneticiGiriş", "-", $"Başarısız yönetici kilit açma denemesi ({result.Message}).");
                return false;
            }

            ApplyAdminLockStatus(_adminLockService.GetStatus());
            await ApplyDecryptedVaultToUiAsync(result.Vault).ConfigureAwait(true);
            CloseUnlockModal();

            if (_pendingNavIndexAfterUnlock >= 0)
            {
                SelectedNavIndex = _pendingNavIndexAfterUnlock;
                _pendingNavIndexAfterUnlock = -1;
            }

            ShowToast(
                IsTurkish ? "Yönetici Oturumu Açıldı" : "Admin Session Unlocked",
                IsTurkish
                    ? $"Şifreli kasa çözüldü ({AllPackages.Count} yazılım, {AllProfiles.Count} paket). İşiniz bitince üst çubuktan kilitleyebilirsiniz."
                    : $"Encrypted vault decrypted ({AllPackages.Count} apps, {AllProfiles.Count} sets). Click Lock in the top bar when done.",
                isError: false);
            AppendUiLog("Bilgi", "YöneticiGiriş", "-", "Yönetici oturumu açıldı ve şifreli yapılandırma kasası çözüldü.");
            ReportOldImportedPaths(result.Vault.ProtectedSettingsJson, result.Vault.SoftwareCatalog);
            return true;
        }
        finally
        {
            IsAdminCryptoBusy = false;
        }
    }

    public async Task<bool> RecoverAdminWithKeyAsync(string newPassphrase, string confirmPassphrase)
    {
        if (!CanUnlockNow()) return false;

        if (string.IsNullOrWhiteSpace(RecoveryKeyInput))
        {
            UnlockErrorMessage = IsTurkish ? "Lütfen kurtarma anahtarını (RBK-...) girin." : "Please enter your recovery key (RBK-...).";
            return false;
        }

        if (!string.Equals(newPassphrase, confirmPassphrase, StringComparison.Ordinal))
        {
            UnlockErrorMessage = IsTurkish ? "Yeni parolalar birbiriyle eşleşmiyor." : "New passphrases do not match.";
            return false;
        }

        IsAdminCryptoBusy = true;
        UnlockErrorMessage = string.Empty;
        try
        {
            var result = await _adminLockService.RecoverAndResetPassphraseAsync(RecoveryKeyInput, newPassphrase).ConfigureAwait(true);
            if (!result.Succeeded || result.Vault is null)
            {
                UnlockErrorMessage = LocalizeLockMessage(result.Message);
                return false;
            }

            ApplyAdminLockStatus(_adminLockService.GetStatus());
            await ApplyDecryptedVaultToUiAsync(result.Vault).ConfigureAwait(true);
            OneTimeRecoveryKey = result.NewRecoveryKey ?? string.Empty;
            CloseUnlockModal();
            SelectedNavIndex = AppPage.Settings; // Shows the new recovery key
            SelectedSettingsTabIndex = 2;

            ShowToast(
                IsTurkish ? "Kurtarma Başarılı" : "Recovery Succeeded",
                IsTurkish
                    ? "Yeni yönetici parolası tanımlandı ve yeni bir kurtarma anahtarı oluşturuldu. Lütfen yeni anahtarı kaydedin!"
                    : "New admin passphrase saved and a fresh recovery key was issued. Save the new key now!",
                isError: false);
            AppendUiLog("Uyarı", "YöneticiKurtarma", "-", "Acil kurtarma anahtarı ile yönetici parolası sıfırlandı.");
            return true;
        }
        finally
        {
            IsAdminCryptoBusy = false;
        }
    }

    public async Task<bool> ChangeAdminPassphraseAsync(string currentPassphrase, string newPassphrase, string confirmPassphrase)
    {
        if (!IsAdminUnlocked || IsAdminCryptoBusy) return false;

        if (!string.Equals(newPassphrase, confirmPassphrase, StringComparison.Ordinal))
        {
            ShowToast(IsTurkish ? "Parolalar Eşleşmiyor" : "Mismatch", IsTurkish ? "Yeni parolalar birbiriyle uyuşmuyor." : "New passphrases do not match.", isError: true);
            return false;
        }

        IsAdminCryptoBusy = true;
        try
        {
            var (ok, message) = await _adminLockService.ChangePassphraseAsync(currentPassphrase, newPassphrase).ConfigureAwait(true);
            ShowToast(
                ok ? (IsTurkish ? "Parola Güncellendi" : "Passphrase Updated") : (IsTurkish ? "Parola Değiştirilemedi" : "Change Failed"),
                message,
                isError: !ok);
            if (ok)
            {
                ResetPassphraseStrengthPreview();
                AppendUiLog("Bilgi", "YöneticiKilidi", "-", "Yönetici parolası başarıyla değiştirildi.");
            }

            return ok;
        }
        finally
        {
            IsAdminCryptoBusy = false;
        }
    }

    public async Task<bool> DisableAdminLockAsync(string currentPassphrase)
    {
        if (IsAdminCryptoBusy || TellIfBusy()) return false;

        IsAdminCryptoBusy = true;
        try
        {
            var (ok, restoredVault, message) = await _adminLockService.DisableAsync(currentPassphrase).ConfigureAwait(true);
            if (!ok || restoredVault is null)
            {
                ShowToast(IsTurkish ? "Kilit Kapatılamadı" : "Failed to Disable", message, isError: true);
                return false;
            }

            // Restore normal editable plaintext JSON files cleanly
            var catalogPath = ResolveDataPath(_settings.CatalogFilePath);
            var profilesPath = ResolveDataPath(_settings.ProfilesFilePath);
            await _catalogService.SaveCatalogAsync(catalogPath, MapImportedPaths(restoredVault.SoftwareCatalog)).ConfigureAwait(true);
            await _catalogService.SaveProfilesAsync(profilesPath, restoredVault.ProfileCatalog).ConfigureAwait(true);
            var restoredSettings = DeserializeSettingsSafe(MapImportedPaths(restoredVault.ProtectedSettingsJson));
            await _configurationService.SaveAsync(_settingsFilePath, restoredSettings).ConfigureAwait(true);
            // Mapped before the map is deleted; the call below would otherwise show the old paths again.
            restoredVault = new AdminVaultPayload
            {
                SchemaVersion = restoredVault.SchemaVersion,
                UpdatedUtc = restoredVault.UpdatedUtc,
                SoftwareCatalog = MapImportedPaths(restoredVault.SoftwareCatalog),
                ProfileCatalog = restoredVault.ProfileCatalog,
                ProtectedSettingsJson = MapImportedPaths(restoredVault.ProtectedSettingsJson)
            };
            ForgetImportedPaths(restoredVault);

            OneTimeRecoveryKey = string.Empty;
            ApplyAdminLockStatus(_adminLockService.GetStatus());
            await ApplyDecryptedVaultToUiAsync(restoredVault).ConfigureAwait(true);

            ShowToast(
                IsTurkish ? "Yönetici Kilidi Kapatıldı" : "Admin Lock Disabled",
                IsTurkish ? "Yapılandırma standart açık moda geri döndürüldü." : "Configuration restored to standard open mode.",
                isError: false);
            AppendUiLog("Uyarı", "YöneticiKilidi", "-", "Yönetici kilidi yönetici doğrulamasıyla kapatıldı.");
            return true;
        }
        finally
        {
            IsAdminCryptoBusy = false;
        }
    }

    private async Task LockByUserAsync()
    {
        if (await ConfirmLeaveSetAsync().ConfigureAwait(true)) await LockAdminSessionAsync(isIdleTimeout: false).ConfigureAwait(true);
    }

    public async Task LockAdminSessionAsync(bool isIdleTimeout)
    {
        if (!IsAdminUnlocked) return;
        var discardsEdits = HasUnsavedSet;

        // Scrub keys immediately in memory
        _adminLockService.Lock();
        OneTimeRecoveryKey = string.Empty;
        ApplyAdminLockStatus(_adminLockService.GetStatus());

        // Purge confidential in-memory views and reload ONLY the signed public kiosk bundle
        MaskedIssuePreviewText = string.Empty;
        IsIssuePanelVisible = false;
        LogRows.Clear();
        ApplyLogFilter();
        HideLoadedData();
        ClearDeploymentHistory();
        NasUsername = string.Empty;
        NasStatusMessage = string.Empty;
        NasDiscoveredItems.Clear();
        FolderDiscoveredItems.Clear();
        if (IsCurrentNavTabLocked()) SelectedNavIndex = AppPage.Setup;

        var (ok, bundle, err) = await _adminLockService.LoadVerifiedKioskBundleAsync().ConfigureAwait(true);
        if (!ok || bundle is null)
        {
            ApplyTamperFailClosedState(err ?? "Kilitli paket doğrulanamadı.");
            OnSetupDataLoaded();
            return;
        }

        await ApplyVerifiedKioskBundleToUiAsync(bundle).ConfigureAwait(true);
        OnSetupDataLoaded();
        await LoadDeploymentHistoryAsync().ConfigureAwait(true);

        var msg = isIdleTimeout
            ? (IsTurkish ? "Boşta kalma süresi dolduğu için yönetici oturumu otomatik kilitlendi." : "Admin session auto-locked due to inactivity.")
            : (IsTurkish ? "Bu bilgisayarda artık yalnızca kurulum ekranı kullanılabilir." : "Only the setup screen can be used on this computer now.");

        if (discardsEdits) msg += " " + L["Sets.EditsDiscarded"];
        StatusBannerText = msg;
        ShowToast(IsTurkish ? "Yönetim kilitlendi" : "Management locked", msg, isError: false);
        AppendUiLog("Bilgi", "YöneticiKilidi", "-", msg);
    }

    private async Task SaveAdminLockRulesAsync()
    {
        if (!IsAdminUnlocked) return;

        IsAdminCryptoBusy = true;
        try
        {
            SyncSettingsFromFields();
            var updatedRules = BuildRulesFromFields();
            await PersistProtectedVaultAsync(updatedRules).ConfigureAwait(true);
            _adminLockRules = updatedRules;
            NotifyAdminLockPropertiesChanged();

            ShowToast(
                IsTurkish ? "Kilit Politikası Güncellendi" : "Lock Policy Updated",
                IsTurkish
                    ? "Yeni erişim kısıtlamaları şifreli kasaya kaydedildi ve dijital olarak yeniden imzalandı."
                    : "Updated access rules saved to encrypted vault and re-signed.",
                isError: false);
            AppendUiLog("Bilgi", "YöneticiKilidi", "-", "Yönetici kilidi erişim kuralları güncellendi.");
        }
        finally
        {
            IsAdminCryptoBusy = false;
        }
    }

    // ==================== UNIFIED VAULT + PLAINTEXT PERSISTENCE ====================

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>
    /// One save after the other, and each one writes what is on the screen when its turn comes. Otherwise a slow one could
    /// write an older state last, for example a set with the password that was just replaced.
    /// </summary>
    private async Task PersistAllProtectedOrPlaintextAsync(bool saveCatalog, bool saveProfiles, bool saveSettings)
    {
        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            await PersistInTurnAsync(saveCatalog, saveProfiles, saveSettings).ConfigureAwait(true);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task PersistInTurnAsync(bool saveCatalog, bool saveProfiles, bool saveSettings)
    {
        if (IsAdminLockEnabled)
        {
            if (!IsAdminUnlocked)
            {
                throw new UnauthorizedAccessException("Yönetici kilidi kapalıyken yapılandırma kaydedilemez.");
            }

            await PersistProtectedVaultAsync(updatedRules: null).ConfigureAwait(true);
            await WriteLockedPlaintextStubsAsync().ConfigureAwait(true);
            return;
        }

        if (saveCatalog || saveProfiles) await SaveCatalogAndSetsAsync(saveCatalog, saveProfiles).ConfigureAwait(true);

        if (saveSettings)
        {
            await _configurationService.SaveAsync(_settingsFilePath, _settings).ConfigureAwait(true);
        }
    }

    private async Task PersistProtectedVaultAsync(AdminLockRules? updatedRules)
    {
        SyncSettingsFromFields();
        var effectiveRules = updatedRules ?? _adminLockRules;
        var vault = BuildFullVaultPayload();
        var kiosk = BuildSanitizedKioskPayload(effectiveRules);
        await _adminLockService.SaveProtectedStateAsync(vault, kiosk, updatedRules).ConfigureAwait(true);
        ForgetImportedPaths(vault);
    }

    private AdminVaultPayload BuildFullVaultPayload()
    {
        var (fullCatalog, fullProfiles) = StoredCatalogAndSets();
        return new AdminVaultPayload
        {
            SchemaVersion = "1.0",
            UpdatedUtc = DateTimeOffset.UtcNow,
            SoftwareCatalog = fullCatalog,
            ProfileCatalog = fullProfiles,
            ProtectedSettingsJson = JsonSerializer.Serialize(_settings, VaultSettingsJsonOptions)
        };
    }

    private PublicKioskBundlePayload BuildSanitizedKioskPayload(AdminLockRules rules)
    {
        // The signed bundle can be read by everybody, so sets with a password go into it in their encrypted form.
        var (readableCatalog, storedProfiles) = StoredCatalogAndSets();
        var visibleProfiles = storedProfiles.Profiles
            .Where(p => p.VisibleInLockedMode)
            .Select(p => p with
            {
                WorkflowNotes = rules.HideWorkflowNotesWhenLocked ? string.Empty : p.WorkflowNotes,
                PackageIds = p.PackageIds.ToList(),
                OptionalPackageIds = []
            })
            .ToList();

        // Include ONLY packages referenced by visible profiles (plus transitive prerequisites).
        var neededPkgIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pkgById = readableCatalog.Packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(visibleProfiles.SelectMany(p => p.PackageIds));

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!neededPkgIds.Add(id)) continue;
            if (pkgById.TryGetValue(id, out var pkg))
            {
                foreach (var prereq in pkg.Prerequisites)
                {
                    if (!neededPkgIds.Contains(prereq)) queue.Enqueue(prereq);
                }
            }
        }

        var approvedPackages = readableCatalog.Packages
            .Where(p => neededPkgIds.Contains(p.Id))
            .ToList();

        return new PublicKioskBundlePayload
        {
            SchemaVersion = "1.0",
            IssuedUtc = DateTimeOffset.UtcNow,
            Rules = rules,
            VisibleProfiles = new DepartmentProfileCatalog { SchemaVersion = "1.0", Profiles = visibleProfiles },
            ApprovedPackages = new SoftwareCatalog { SchemaVersion = _catalog.SchemaVersion, Packages = approvedPackages },
            RuntimeSettingsJson = JsonSerializer.Serialize(_settings, VaultSettingsJsonOptions)
        };
    }

    private async Task WriteLockedPlaintextStubsAsync()
    {
        // Scrub plaintext catalog & profiles on disk so Notepad inspection reveals ZERO confidential data!
        var catalogPath = ResolveDataPath(_settings.CatalogFilePath);
        var profilesPath = ResolveDataPath(_settings.ProfilesFilePath);
        await _catalogService.SaveCatalogAsync(catalogPath, new SoftwareCatalog { SchemaVersion = "1.0-vault-locked", Packages = [] }).ConfigureAwait(true);
        await _catalogService.SaveProfilesAsync(profilesPath, new DepartmentProfileCatalog { SchemaVersion = "1.0-vault-locked", Profiles = [] }).ConfigureAwait(true);
    }

    private AdminLockRules BuildRulesFromFields() => new()
    {
        LockDepartmentProfiles = RuleLockDepartments,
        LockSoftwareCatalog = RuleLockCatalog,
        LockSettings = RuleLockSettings,
        LockRawDiagnostics = RuleLockDiagnostics,
        BlockUninstallWhenLocked = RuleBlockUninstall,
        HideWorkflowNotesWhenLocked = RuleHideWorkflowNotes,
        LockInstallModeSelector = RuleLockInstallMode,
        AutoLockIdleMinutes = SelectedIdleTimeoutOption?.Minutes ?? 10
    };

    private void SyncRuleFieldsFromModel(AdminLockRules rules)
    {
        RuleLockDepartments = rules.LockDepartmentProfiles;
        RuleLockCatalog = rules.LockSoftwareCatalog;
        RuleLockSettings = rules.LockSettings;
        RuleLockDiagnostics = rules.LockRawDiagnostics;
        RuleBlockUninstall = rules.BlockUninstallWhenLocked;
        RuleHideWorkflowNotes = rules.HideWorkflowNotesWhenLocked;
        RuleLockInstallMode = rules.LockInstallModeSelector;

        var opt = IdleTimeoutOptions.FirstOrDefault(o => o.Minutes == rules.AutoLockIdleMinutes) ?? IdleTimeoutOptions[1];
        SelectedIdleTimeoutOption = opt;
    }

    private void ApplyAdminLockStatus(AdminLockStatusSnapshot status)
    {
        _adminLockRules = status.Rules;
        SyncRuleFieldsFromModel(status.Rules);
        AdminLockState = status.State;
        IsSecurityTamperDetected = status.IsTamperDetected;
        SecurityTamperMessage = LocalizeLockMessage(status.TamperReason ?? string.Empty);
    }

    private string LocalizeLockMessage(string message) => !IsTurkish && message == AdminLockService.OlderFilesMessage
        ? "The security files are older than the last version known on this computer (an old copy may have been restored)."
        : message;

    private void ApplySettingsObjectToUi(AppSettings loaded)
    {
        _settings = loaded;
        if (_savedAppearance is null) SelectedLanguage = _settings.Language;
        SelectedInstallMode = _settings.DefaultInstallMode;
        DefaultUpdatePolicy = _settings.DefaultUpdatePolicy;

        var rawSource = _settings.SourceLocations.FirstOrDefault()?.Path ?? "installers";
        SourcePathSetting = ResolveDataPath(rawSource);
        NasUncPath = rawSource.StartsWith(@"\\", StringComparison.Ordinal) ? rawSource : @"\\NAS-SERVER\Software";
        CachePathSetting = ResolveDataPath(_settings.LocalCacheDirectory);
        FolderImportCopyTargetPath = SourcePathSetting;
        IssueTrackerRepoUrlSetting = _settings.IssueTrackerRepoUrl;
        RequireSha256Setting = _settings.RequireSha256Verification;
        RequireAuthenticodeSetting = _settings.RequireAuthenticodeSignature;
        AllowOnlineFallbackSetting = _settings.AllowOnlineFallback;
        EnableWinGetSetting = _settings.EnableWinGetFallback;
        if (_savedAppearance is null) ThemePreference = Application.Appearance.ThemeResolver.Parse(_settings.Theme);

        var configuredDrive = AvailableDrives.FirstOrDefault(d =>
            string.Equals(d.DriveRoot, _settings.TargetInstallDrive, StringComparison.OrdinalIgnoreCase));
        SelectedTargetDrive = configuredDrive is not null && !configuredDrive.IsBlocked
            ? configuredDrive
            : AvailableDrives.FirstOrDefault(d => d.IsSafe) ?? AvailableDrives.FirstOrDefault();
    }

    private static AppSettings DeserializeSettingsSafe(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new AppSettings();
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json, VaultSettingsJsonOptions) ?? new AppSettings();
            ConfigurationService.Validate(settings);
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new AppSettings();
        }
    }

    private bool IsCurrentNavTabLocked() => SelectedNavIndex switch
    {
        AppPage.Sets => IsDepartmentsTabLocked,
        AppPage.Software => IsCatalogTabLocked,
        AppPage.History => IsLogsTabLocked && SelectedHistoryTabIndex == 1,
        AppPage.Settings => IsSettingsTabLocked,
        _ => false
    };

    private void NotifyAdminLockPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsAdminLockEnabled));
        OnPropertyChanged(nameof(IsAdminLockDisabled));
        OnPropertyChanged(nameof(IsAdminUnlocked));
        OnPropertyChanged(nameof(IsAdminLockedMode));
        OnPropertyChanged(nameof(ShowReportsFolder));
        OnPropertyChanged(nameof(IsDepartmentsTabLocked));
        OnPropertyChanged(nameof(IsCatalogTabLocked));
        OnPropertyChanged(nameof(IsLogsTabLocked));
        OnPropertyChanged(nameof(IsSettingsTabLocked));
        OnPropertyChanged(nameof(CanAccessDepartmentsTab));
        OnPropertyChanged(nameof(CanAccessCatalogTab));
        OnPropertyChanged(nameof(CanAccessLogsTab));
        OnPropertyChanged(nameof(CanAccessSettingsTab));
        OnPropertyChanged(nameof(CanModifyPreFlightQueue));
        OnPropertyChanged(nameof(CanChangeInstallMode));
        OnPropertyChanged(nameof(CanUninstallApps));
        OnPropertyChanged(nameof(AdminLockPillText));
        OnPropertyChanged(nameof(ShowLockEntry));
        OnPropertyChanged(nameof(AdminLockStatusBadgeText));
        LockAdminSessionCommand?.RaiseCanExecuteChanged();
        SaveAdminLockRulesCommand?.RaiseCanExecuteChanged();
        NotifyUpdatesChanged();
        RefreshCommandStates();
        RefreshSetup();
    }
}
