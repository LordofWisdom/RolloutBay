using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using RolloutBay.Application.Appearance;
using RolloutBay.Application.Catalog;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Reporting;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Desktop.Services;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxUiLogRows = 1000;
    private const string AllCategoryValue = "Tümü";
    private const string AllOnlineCategoriesValue = "Tüm Kategoriler";
    private const string AllOnlinePricingValue = "Tüm Lisanslar";
    private const string AutoSoftwareLanguageCode = "auto";

    private static readonly StringComparer TurkishComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), ignoreCase: true);

    public const string AppVersionNumber = "v0.9.5-beta";
    public const string DeveloperNameValue = "Mustafa Gültekin";
    public const string DeveloperGitHubUrl = "https://github.com/LordofWisdom";
    public const string DeveloperLinkedInUrl = "https://www.linkedin.com/in/mustafa1gultekin/";

    private readonly LocalizationService _localization = new();
    private readonly ConfigurationService _configurationService = new(LocalizationService.LanguageFor(CultureInfo.CurrentUICulture));
    private readonly CatalogService _catalogService = new();
    private readonly SystemEnvironmentProvider _environmentProvider = new();
    private readonly DiskSafetyAnalyzer _driveSafetyAnalyzer = new();
    private readonly InstalledSoftwareDetector _softwareDetector = new();
    private readonly WinGetCatalogSearchService _onlineSearchService = new();
    private readonly AppIconService _iconService = new();

    private readonly AppFolders _folders = AppFolders.Locate();
    private readonly string _settingsFilePath;
    private AppSettings _settings = new();
    private SoftwareCatalog _catalog = new();
    private CancellationTokenSource? _deploymentCts;
    private CancellationTokenSource? _liveDetailsCts;
    private CancellationTokenSource _iconLoadCts = new();
    private DispatcherTimer? _toastAutoDismissTimer;
    private DispatcherTimer? _deploymentElapsedTimer;
    private DateTimeOffset _deploymentStartedUtc;
    private string _deploymentElapsedText = "00:00";
    private SessionHistoryItem? _selectedHistoryItem;
    private string? _lastGeneratedHtmlReportPath;
    private string _logSearchQuery = string.Empty;

    private int _selectedNavIndex;
    private int _selectedCatalogTabIndex;
    private int _selectedSettingsTabIndex;
    private string _searchQuery = string.Empty;
    private string _selectedCategory = AllCategoryValue;

    // Active Department Profile Context (shows ONLY that department's apps when applied)

    // Scalable Department Profile filtering
    private string _dashboardProfileSearchQuery = string.Empty;
    private string _profileSearchQuery = string.Empty;
    private string _profilePackageSearchQuery = string.Empty;

    // Human-readable Enum & Language options
    private InstallMode _selectedInstallMode = InstallMode.HybridOfflineFirst;
    private UpdatePolicy _defaultUpdatePolicy = UpdatePolicy.AskBeforeDownload;
    private LocalizedEnumOption<InstallMode> _selectedInstallModeOption;
    private LocalizedEnumOption<UpdatePolicy> _selectedDefaultUpdatePolicyOption;
    private LocalizedEnumOption<UpdatePolicy> _selectedEditPkgUpdatePolicyOption;
    private LocalizedEnumOption<FolderImportMode> _selectedFolderImportModeOption;
    private LocalizedEnumOption<CatalogStatusFilter> _selectedCatalogStatusFilterOption;
    private LocalizedEnumOption<LogSeverityFilter> _selectedLogSeverityFilterOption;
    private AppLanguageOption _selectedAppLanguageOption;
    private SoftwareLanguageOption _selectedSoftwareLanguageOption;

    private bool _isDeploying;
    private bool _isUninstalling;
    private bool _isDownloading;
    private double _downloadProgressPercent;
    private string _downloadStatusText = string.Empty;
    private double _progressPercent;
    private string _statusBannerText = string.Empty;
    private bool _preFlightCanProceed;
    private bool _hasPreFlightRun;
    private bool _rebootRecommended;
    private ThemePreference _themePreference = ThemePreference.System;
    private bool _windowsIsDark;
    private InstallSessionSummary? _lastSessionSummary;
    private string _lastExportedReportNotice = string.Empty;
    private string _updateBannerText = string.Empty;
    private bool _hasPendingUpdates;

    // Toast notification banner state (with automatic dismiss timer)
    private bool _isToastVisible;
    private string _toastTitle = string.Empty;
    private string _toastMessage = string.Empty;
    private bool _isToastError;
    private string _toastActionLabel = string.Empty;
    private Action? _toastActionCallback;

    // Settings & Disk Safety fields
    private string _sourcePathSetting = string.Empty;
    private string _cachePathSetting = string.Empty;
    private string _issueTrackerRepoUrlSetting = string.Empty;
    private DriveOptionViewModel? _selectedTargetDrive;
    private bool _allowCautionDriveConfirmation;
    private bool _requireSha256Setting = true;
    private bool _requireAuthenticodeSetting = true;
    private bool _allowOnlineFallbackSetting = true;
    private bool _enableWinGetSetting = true;
    private string _selectedLanguage = "tr-TR";

    // Local Folder Batch Import ("Klasörden Getir") fields
    private string _folderImportSourcePath = string.Empty;
    private bool _folderImportIncludeSubfolders = true;
    private string _folderImportCopyTargetPath = string.Empty;
    private string _folderImportStatusMessage = "Kurulum dosyalarınızın (.exe, .msi, .msix) bulunduğu klasörü seçin; ürün adı, sürüm, üretici ve sessiz kurulum parametreleri otomatik okunur.";

    // NAS Connection Panel fields (password is NEVER stored in VM or disk)
    private string _nasUncPath = @"\\NAS-SERVER\Software";
    private string _nasUsername = string.Empty;
    private string _nasStatusMessage = "NAS/SMB paylaşım adresini girip 'Bağlantıyı Test Et ve Tara' butonuna tıklayın. Kimlik bilgileri diske kaydedilmez.";

    // Online Database Search & Instant Filtering fields
    private readonly List<OnlineCatalogRowViewModel> _allOnlineCatalogRows = [];
    private OnlineCatalogRowViewModel? _selectedOnlineEntry;
    private bool _isOnlineDetailPanelOpen = true;
    private string _onlineSearchQuery = string.Empty;
    private string _selectedOnlineCategory = AllOnlineCategoriesValue;
    private string _selectedOnlinePricingFilter = AllOnlinePricingValue;
    private bool _isLiveWinGetSearchActive;
    private string _onlineStatusMessage = "Resmi Microsoft WinGet & Store doğrulamalı kurumsal yazılım kataloğu hazır.";

    // Masked Diagnostics / GitHub Issue fields
    private bool _isIssuePanelVisible;
    private bool _maskSensitiveDataForIssue = true;
    private string _customRedactionTermsInput = string.Empty;
    private string _issueOperatorSummary = string.Empty;
    private string _maskedIssuePreviewText = string.Empty;
    private string _maskedIssuePrivacyBadge = "Varsayılan gizlilik koruması: Kişisel, şirket ve cihaz verileri maskelenir.";
    private MaskedGitHubIssueReport? _lastGeneratedIssueReport;

    // Department Profile Editor fields
    private DepartmentProfileViewModel? _selectedProfileForEdit;
    private string _editProfileName = string.Empty;
    private string _editProfileCategory = string.Empty;
    private string _editProfileDescription = string.Empty;
    private string _editProfileWorkflowNotes = string.Empty;

    // Package Editor fields
    private PackageItemViewModel? _selectedPackageForEdit;
    private int _selectedHistoryTabIndex;
    private string _editPkgId = string.Empty;
    private string _editPkgName = string.Empty;
    private string _editPkgVendor = string.Empty;
    private string _editPkgVersion = string.Empty;
    private string _editPkgCategory = "Genel";
    private string _editPkgRelativePath = string.Empty;
    private string _editPkgCustomSourceDir = string.Empty;
    private string _editPkgOfficialUrl = string.Empty;
    private string _editPkgPublisher = string.Empty;
    private string _editPkgWingetId = string.Empty;
    private string _editPkgSha256 = string.Empty;
    private string _editPkgSilentArgs = "/S";
    private UpdatePolicy _editPkgUpdatePolicy = UpdatePolicy.AskBeforeDownload;
    private PackageOrigin _editPkgOrigin = PackageOrigin.ManualLocal;
    private bool _editPkgAllowOnlineUpdate;

    public ObservableCollection<PackageItemViewModel> AllPackages { get; } = [];
    public ObservableCollection<PackageItemViewModel> FilteredPackages { get; } = [];
    public ObservableCollection<string> Categories { get; } = [AllCategoryValue];
    public ObservableCollection<DepartmentProfileViewModel> AllProfiles { get; } = [];
    public ObservableCollection<DepartmentProfileViewModel> FilteredProfiles { get; } = [];
    public ObservableCollection<DepartmentProfileViewModel> DashboardFilteredProfiles { get; } = [];
    public ObservableCollection<ProfilePackageToggleItem> ProfilePackageToggles { get; } = [];
    public ObservableCollection<ProfilePackageToggleItem> FilteredProfilePackageToggles { get; } = [];
    public ObservableCollection<FolderDiscoveredItemViewModel> FolderDiscoveredItems { get; } = [];
    public ObservableCollection<FolderDiscoveredItemViewModel> NasDiscoveredItems { get; } = [];
    public ObservableCollection<OnlineCatalogRowViewModel> OnlineCatalogItems { get; } = [];
    public ObservableCollection<string> OnlineCatalogCategories { get; } = [AllOnlineCategoriesValue];
    public ObservableCollection<string> OnlinePricingFilters { get; } =
    [
        AllOnlinePricingValue,
        "Ücretsiz (Açık Kaynak)",
        "Ücretsiz",
        "Freemium",
        "Ücretli / Kurumsal Lisans"
    ];
    public ObservableCollection<DriveOptionViewModel> AvailableDrives { get; } = [];
    public ObservableCollection<PreFlightRowViewModel> PreFlightRows { get; } = [];
    public ObservableCollection<PreFlightRowViewModel> PreFlightSystemRows { get; } = [];
    public ObservableCollection<OutcomeRowViewModel> LiveOutcomeRows { get; } = [];
    public ObservableCollection<UiLogRow> LogRows { get; } = [];
    public ObservableCollection<UiLogRow> FilteredLogRows { get; } = [];
    public ObservableCollection<SessionHistoryItem> DeploymentHistory { get; } = [];

    public ObservableCollection<LocalizedEnumOption<InstallMode>> InstallModeOptions { get; } = [];
    public ObservableCollection<LocalizedEnumOption<UpdatePolicy>> UpdatePolicyOptions { get; } = [];
    public ObservableCollection<LocalizedEnumOption<FolderImportMode>> FolderImportModeOptions { get; } = [];
    public ObservableCollection<LocalizedEnumOption<CatalogStatusFilter>> CatalogStatusFilterOptions { get; } = [];
    public ObservableCollection<LocalizedEnumOption<LogSeverityFilter>> LogSeverityFilterOptions { get; } = [];
    public ObservableCollection<AppLanguageOption> AppLanguageOptions { get; } = [];
    public ObservableCollection<SoftwareLanguageOption> SoftwareLanguageOptions { get; } = [];

    public LocalizationProxy L { get; }

    public RelayCommand SelectNavCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand ApplyProfileCommand { get; }
    public RelayCommand NewProfileCommand { get; }
    public RelayCommand RevertSetCommand { get; }
    public RelayCommand AutomaticSetIconCommand { get; }
    public RelayCommand OpenSetsCommand { get; }
    public AsyncRelayCommand DuplicateProfileCommand { get; }
    public AsyncRelayCommand<string> ApplyDepartmentTemplateCommand { get; }
    public AsyncRelayCommand SaveProfileCommand { get; }
    public AsyncRelayCommand DeleteProfileCommand { get; }
    public RelayCommand NewPackageCommand { get; }
    public RelayCommand OpenFolderImportTabCommand { get; }
    public RelayCommand BackToSoftwareCommand { get; }
    public RelayCommand OpenOnlineCatalogTabCommand { get; }
    public RelayCommand OpenNasTabCommand { get; }
    public RelayCommand OpenManualAddTabCommand { get; }
    public RelayCommand EditPackageCommand { get; }
    public AsyncRelayCommand RemovePackageCommand { get; }
    public AsyncRelayCommand<PackageItemViewModel> RemovePackageDirectCommand { get; }
    public AsyncRelayCommand<object> UninstallPackageCommand { get; }
    public AsyncRelayCommand BrowseLocalInstallerCommand { get; }
    public AsyncRelayCommand SavePackageCommand { get; }
    public RelayCommand BrowseFolderImportSourceCommand { get; }
    public RelayCommand BrowseFolderCopyTargetCommand { get; }
    public AsyncRelayCommand ScanLocalFolderCommand { get; }
    public RelayCommand SelectAllFolderItemsCommand { get; }
    public RelayCommand ClearFolderItemsCommand { get; }
    public AsyncRelayCommand ImportSelectedFolderPackagesCommand { get; }
    public AsyncRelayCommand ImportNasPackagesCommand { get; }
    public AsyncRelayCommand SearchOnlineDatabaseCommand { get; }
    public RelayCommand ResetOnlineCatalogCommand { get; }
    public RelayCommand ToggleOnlineDetailPanelCommand { get; }
    public RelayCommand OpenSelectedEntryHomepageCommand { get; }
    public AsyncRelayCommand<string> ApplyStarterBundleCommand { get; }
    public AsyncRelayCommand<OnlineCatalogRowViewModel> ImportOnlineEntryCommand { get; }
    public AsyncRelayCommand<OnlineCatalogRowViewModel> RemoveOnlineEntryCommand { get; }
    public AsyncRelayCommand ScanInstalledCommand { get; }
    public AsyncRelayCommand ScanLocalSourceCommand { get; }
    public AsyncRelayCommand CheckUpdatesCommand { get; }
    public AsyncRelayCommand DownloadPackageUpdateCommand { get; }
    public AsyncRelayCommand<PackageItemViewModel> DownloadSinglePackageCommand { get; }
    public RelayCommand ResetToSafeSystemDriveCommand { get; }
    public RelayCommand RunPreFlightCommand { get; }
    public RelayCommand GenerateMaskedIssueCommand { get; }
    public RelayCommand CopyMaskedIssueCommand { get; }
    public RelayCommand OpenGitHubIssueCommand { get; }
    public AsyncRelayCommand SaveMaskedIssueFileCommand { get; }
    public RelayCommand ClearLogsCommand { get; }
    public RelayCommand OpenLogsFolderCommand { get; }
    public AsyncRelayCommand ExportReportsCommand { get; }
    public RelayCommand OpenHtmlReportCommand { get; }
    public RelayCommand OpenReportsFolderCommand { get; }
    public AsyncRelayCommand ExportConfigBundleCommand { get; }
    public AsyncRelayCommand ImportConfigBundleMergeCommand { get; }
    public AsyncRelayCommand ImportConfigBundleReplaceCommand { get; }
    public AsyncRelayCommand SaveSettingsCommand { get; }
    public RelayCommand BrowseSourceFolderCommand { get; }
    public RelayCommand OpenSourceFolderCommand { get; }
    public RelayCommand BrowseCacheFolderCommand { get; }
    public RelayCommand OpenCacheFolderCommand { get; }
    public RelayCommand OpenDeveloperGitHubCommand { get; }
    public RelayCommand OpenDeveloperLinkedInCommand { get; }
    public RelayCommand DismissToastCommand { get; }
    public RelayCommand ExecuteToastActionCommand { get; }

    public SystemEnvironmentSnapshot EnvironmentInfo { get; }

    public string DeveloperName { get; } = DeveloperNameValue;
    public string AppVersionLabel { get; } = AppVersionNumber;

    public MainViewModel()
    {
        _settingsFilePath = ResolveDataPath(@"config\settings.json");
        EnvironmentInfo = _environmentProvider.GetEnvironment();
        L = new LocalizationProxy(_localization);

        AppLanguageOptions.Add(new AppLanguageOption("tr-TR", "Türkçe"));
        AppLanguageOptions.Add(new AppLanguageOption("en-US", "English"));
        _selectedAppLanguageOption = AppLanguageOptions[0];

        InstallModeOptions.Add(new LocalizedEnumOption<InstallMode>(InstallMode.HybridOfflineFirst, _localization.GetString("Mode.HybridOfflineFirst")));
        InstallModeOptions.Add(new LocalizedEnumOption<InstallMode>(InstallMode.OfflineOnly, _localization.GetString("Mode.OfflineOnly")));
        InstallModeOptions.Add(new LocalizedEnumOption<InstallMode>(InstallMode.OnlineOnly, _localization.GetString("Mode.OnlineOnly")));
        _selectedInstallModeOption = InstallModeOptions[0];

        UpdatePolicyOptions.Add(new LocalizedEnumOption<UpdatePolicy>(UpdatePolicy.AskBeforeDownload, _localization.GetString("UpdatePolicy.AskBeforeDownload")));
        UpdatePolicyOptions.Add(new LocalizedEnumOption<UpdatePolicy>(UpdatePolicy.AutoDownload, _localization.GetString("UpdatePolicy.AutoDownload")));
        UpdatePolicyOptions.Add(new LocalizedEnumOption<UpdatePolicy>(UpdatePolicy.ManualOnly, _localization.GetString("UpdatePolicy.ManualOnly")));
        _selectedDefaultUpdatePolicyOption = UpdatePolicyOptions[0];
        _selectedEditPkgUpdatePolicyOption = UpdatePolicyOptions[0];

        FolderImportModeOptions.Add(new LocalizedEnumOption<FolderImportMode>(FolderImportMode.UseExistingLocation, "Bulunduğu klasörde kalsın"));
        FolderImportModeOptions.Add(new LocalizedEnumOption<FolderImportMode>(FolderImportMode.CopyToTargetFolder, "Başka bir klasöre kopyala"));
        _selectedFolderImportModeOption = FolderImportModeOptions[0];

        CatalogStatusFilterOptions.Add(new LocalizedEnumOption<CatalogStatusFilter>(CatalogStatusFilter.All, "Durum: Tümü"));
        CatalogStatusFilterOptions.Add(new LocalizedEnumOption<CatalogStatusFilter>(CatalogStatusFilter.Selected, "Seçili Olanlar"));
        CatalogStatusFilterOptions.Add(new LocalizedEnumOption<CatalogStatusFilter>(CatalogStatusFilter.Installed, "Cihazda Kurulu"));
        CatalogStatusFilterOptions.Add(new LocalizedEnumOption<CatalogStatusFilter>(CatalogStatusFilter.NotInstalled, "Kurulu Değil"));
        CatalogStatusFilterOptions.Add(new LocalizedEnumOption<CatalogStatusFilter>(CatalogStatusFilter.HasUpdate, "Güncelleme Var"));
        _selectedCatalogStatusFilterOption = CatalogStatusFilterOptions[0];

        LogSeverityFilterOptions.Add(new LocalizedEnumOption<LogSeverityFilter>(LogSeverityFilter.All, "Seviye: Tümü"));
        LogSeverityFilterOptions.Add(new LocalizedEnumOption<LogSeverityFilter>(LogSeverityFilter.Info, "Bilgi"));
        LogSeverityFilterOptions.Add(new LocalizedEnumOption<LogSeverityFilter>(LogSeverityFilter.Warning, "Uyarı"));
        LogSeverityFilterOptions.Add(new LocalizedEnumOption<LogSeverityFilter>(LogSeverityFilter.Error, "Hata"));
        _selectedLogSeverityFilterOption = LogSeverityFilterOptions[0];

        SoftwareLanguageOptions.Add(new SoftwareLanguageOption(AutoSoftwareLanguageCode, SameLanguageLabel()));
        SoftwareLanguageOptions.Add(new SoftwareLanguageOption("tr-TR", "Türkçe"));
        SoftwareLanguageOptions.Add(new SoftwareLanguageOption("en-US", "English"));
        _selectedSoftwareLanguageOption = SoftwareLanguageOptions[0];

        SelectNavCommand = new RelayCommand(param =>
        {
            if (param is string s && int.TryParse(s, CultureInfo.InvariantCulture, out var idx))
            {
                SelectedNavIndex = idx;
            }
            else if (param is int i)
            {
                SelectedNavIndex = i;
            }
        });
        SelectAllCommand = new RelayCommand(SelectAllVisible);
        ClearSelectionCommand = new RelayCommand(ClearSelection);
        ApplyProfileCommand = new RelayCommand(ApplyDepartmentProfileAndPrepare);
        NewProfileCommand = new RelayCommand(StartNewProfile);
        RevertSetCommand = new RelayCommand(() => LoadProfileIntoEditor(SelectedProfileForEdit));
        AutomaticSetIconCommand = new RelayCommand(() => EditSet(ref _editProfileIcon, string.Empty, nameof(EditSetIcon)));
        OpenSetsCommand = new RelayCommand(() => SelectedNavIndex = AppPage.Sets, () => !IsDeploying);
        DuplicateProfileCommand = new AsyncRelayCommand(DuplicateSelectedProfileAsync, () => !IsBusy && SelectedProfileForEdit is { IsLocked: false }, HandleUnexpectedCommandException);
        ApplyDepartmentTemplateCommand = new AsyncRelayCommand<string>(ApplyDepartmentTemplateAsync, _ => !IsBusy, HandleUnexpectedCommandException);
        SaveProfileCommand = new AsyncRelayCommand(SaveProfileAsync, CanSaveSet, HandleUnexpectedCommandException);
        DeleteProfileCommand = new AsyncRelayCommand(DeleteSelectedProfileAsync, () => !IsBusy && SelectedProfileForEdit is not null, HandleUnexpectedCommandException);

        NewPackageCommand = new RelayCommand(StartNewManualPackage);
        BackToSoftwareCommand = new RelayCommand(() => SelectedCatalogTabIndex = 0);
        OpenFolderImportTabCommand = new RelayCommand(() => { SelectedNavIndex = AppPage.Software; SelectedCatalogTabIndex = 1; });
        OpenOnlineCatalogTabCommand = new RelayCommand(() => { SelectedNavIndex = AppPage.Software; SelectedCatalogTabIndex = 2; });
        OpenNasTabCommand = new RelayCommand(() => { SelectedNavIndex = AppPage.Software; SelectedCatalogTabIndex = 3; });
        OpenManualAddTabCommand = new RelayCommand(() => { StartNewManualPackage(); SelectedNavIndex = AppPage.Software; SelectedCatalogTabIndex = 4; });

        EditPackageCommand = new RelayCommand(param =>
        {
            if (param is PackageItemViewModel pkg)
            {
                SelectedPackageForEdit = pkg;
                SelectedCatalogTabIndex = 4;
            }
        });
        RemovePackageCommand = new AsyncRelayCommand(RemoveSelectedPackageAsync, () => !IsBusy && SelectedPackageForEdit is not null, HandleUnexpectedCommandException);
        RemovePackageDirectCommand = new AsyncRelayCommand<PackageItemViewModel>(RemovePackageDirectAsync, _ => !IsBusy, HandleUnexpectedCommandException);
        UninstallPackageCommand = new AsyncRelayCommand<object>(UninstallSoftwareFromDeviceAsync, _ => !IsBusy, HandleUnexpectedCommandException);

        BrowseLocalInstallerCommand = new AsyncRelayCommand(BrowseLocalInstallerAsync, () => !IsBusy, HandleUnexpectedCommandException);
        SavePackageCommand = new AsyncRelayCommand(SavePackageAsync, () => !IsBusy && !string.IsNullOrWhiteSpace(EditPkgName), HandleUnexpectedCommandException);

        BrowseFolderImportSourceCommand = new RelayCommand(BrowseFolderImportSource, () => !IsBusy);
        BrowseFolderCopyTargetCommand = new RelayCommand(BrowseFolderCopyTarget, () => !IsBusy);
        ScanLocalFolderCommand = new AsyncRelayCommand(ScanLocalFolderAsync, () => !IsBusy && !string.IsNullOrWhiteSpace(FolderImportSourcePath), HandleUnexpectedCommandException);
        SelectAllFolderItemsCommand = new RelayCommand(() => { foreach (var i in FolderDiscoveredItems) i.IsSelected = true; });
        ClearFolderItemsCommand = new RelayCommand(() => { foreach (var i in FolderDiscoveredItems) i.IsSelected = false; });
        ImportSelectedFolderPackagesCommand = new AsyncRelayCommand(ImportSelectedFolderPackagesAsync, () => !IsBusy && FolderDiscoveredItems.Count > 0, HandleUnexpectedCommandException);

        ImportNasPackagesCommand = new AsyncRelayCommand(ImportSelectedNasPackagesAsync, () => !IsBusy && NasDiscoveredItems.Count > 0, HandleUnexpectedCommandException);
        SearchOnlineDatabaseCommand = new AsyncRelayCommand(SearchOnlineDatabaseAsync, () => !IsBusy, HandleUnexpectedCommandException);
        ResetOnlineCatalogCommand = new RelayCommand(ResetOnlineCatalogFilters, () => !IsBusy);
        ToggleOnlineDetailPanelCommand = new RelayCommand(() => IsOnlineDetailPanelOpen = !IsOnlineDetailPanelOpen);
        OpenSelectedEntryHomepageCommand = new RelayCommand(OpenSelectedEntryHomepage, () => SelectedOnlineEntry?.HasHomepage == true);
        ApplyStarterBundleCommand = new AsyncRelayCommand<string>(ApplyStarterBundleAsync, _ => !IsBusy, HandleUnexpectedCommandException);
        ImportOnlineEntryCommand = new AsyncRelayCommand<OnlineCatalogRowViewModel>(ImportOnlineEntryAsync, _ => !IsBusy, HandleUnexpectedCommandException);
        RemoveOnlineEntryCommand = new AsyncRelayCommand<OnlineCatalogRowViewModel>(RemoveOnlineEntryAsync, _ => !IsBusy, HandleUnexpectedCommandException);
        ScanInstalledCommand = new AsyncRelayCommand(ScanInstalledSoftwareAsync, () => !IsBusy, HandleUnexpectedCommandException);
        ScanLocalSourceCommand = new AsyncRelayCommand(ScanLocalSourcesAsync, () => !IsBusy, HandleUnexpectedCommandException);
        CheckUpdatesCommand = new AsyncRelayCommand(CheckOfficialUpdatesAsync, () => !IsBusy, HandleUnexpectedCommandException);
        DownloadPackageUpdateCommand = new AsyncRelayCommand(DownloadSelectedOrUpdatedPackagesAsync, () => !IsBusy, HandleUnexpectedCommandException);
        DownloadSinglePackageCommand = new AsyncRelayCommand<PackageItemViewModel>(DownloadSinglePackageFromUiAsync, _ => !IsBusy, HandleUnexpectedCommandException);

        ResetToSafeSystemDriveCommand = new RelayCommand(ResetToSafeSystemDrive);
        RunPreFlightCommand = new RelayCommand(RunPreFlightCheck, () => !IsBusy);

        GenerateMaskedIssueCommand = new RelayCommand(() => GenerateMaskedIssueReport(openPanel: true));
        CopyMaskedIssueCommand = new RelayCommand(CopyMaskedIssueToClipboard);
        OpenGitHubIssueCommand = new RelayCommand(OpenGitHubIssueInBrowser, () => HasConfiguredGitHubRepo);
        SaveMaskedIssueFileCommand = new AsyncRelayCommand(SaveMaskedIssueFileAsync, null, HandleUnexpectedCommandException);
        ClearLogsCommand = new RelayCommand(ClearLogs);
        OpenLogsFolderCommand = new RelayCommand(OpenLogsFolder);

        ExportReportsCommand = new AsyncRelayCommand(ExportReportsAsync, () => LastSessionSummary is not null, HandleUnexpectedCommandException);
        OpenHtmlReportCommand = new RelayCommand(OpenSelectedHtmlReport, () => !string.IsNullOrWhiteSpace(_lastGeneratedHtmlReportPath) && File.Exists(_lastGeneratedHtmlReportPath));
        OpenReportsFolderCommand = new RelayCommand(OpenReportsFolder);
        ExportConfigBundleCommand = new AsyncRelayCommand(ExportConfigBundleAsync, () => !IsBusy, HandleUnexpectedCommandException);
        ImportConfigBundleMergeCommand = new AsyncRelayCommand(() => ImportConfigBundleAsync(replaceExisting: false), () => !IsBusy, HandleUnexpectedCommandException);
        ImportConfigBundleReplaceCommand = new AsyncRelayCommand(() => ImportConfigBundleAsync(replaceExisting: true), () => !IsBusy, HandleUnexpectedCommandException);
        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync, () => !IsBusy, HandleUnexpectedCommandException);
        BrowseSourceFolderCommand = new RelayCommand(BrowseSourceFolder);
        OpenSourceFolderCommand = new RelayCommand(() => OpenFolderInExplorer(SourcePathSetting));
        BrowseCacheFolderCommand = new RelayCommand(BrowseCacheFolder);
        OpenCacheFolderCommand = new RelayCommand(() => OpenFolderInExplorer(CachePathSetting));

        OpenDeveloperGitHubCommand = new RelayCommand(() => OpenSafeExternalUrl(DeveloperGitHubUrl));
        OpenDeveloperLinkedInCommand = new RelayCommand(() => OpenSafeExternalUrl(DeveloperLinkedInUrl));
        DismissToastCommand = new RelayCommand(DismissToast);
        ExecuteToastActionCommand = new RelayCommand(() =>
        {
            var cb = _toastActionCallback;
            DismissToast();
            cb?.Invoke();
        });

        _statusBannerText = _localization.GetString("Status.Ready");
        _folderImportCopyTargetPath = ResolveDataPath("installers");
        AllPackages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(TotalPackageCount));
            OnPropertyChanged(nameof(SelectedPackageCount));
            OnPropertyChanged(nameof(HasSelectedPackages));
            OnPropertyChanged(nameof(IsCatalogEmpty));
            OnPropertyChanged(nameof(HasCatalogPackages));
        };
        LiveOutcomeRows.CollectionChanged += (_, _) => NotifyOutcomeCountsChanged();

        if (System.Windows.Application.Current is not null)
        {
            _toastAutoDismissTimer = new DispatcherTimer();
            _toastAutoDismissTimer.Tick += (_, _) => DismissToast();

            _deploymentElapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _deploymentElapsedTimer.Tick += (_, _) =>
            {
                var elapsed = DateTimeOffset.UtcNow - _deploymentStartedUtc;
                DeploymentElapsedText = elapsed.TotalHours >= 1
                    ? elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
                    : elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
            };
        }

        InitializeUpdates();
        InitializeSetPasswords();
        InitializeSetup();
        InitializeAdminLockSubsystem();
        LoadAvailableDrives();
        _wasUsedPortably = _folders.HasTracesOfPortableUse;
        LoadCuratedOnlineCatalog();
    }

    public bool IsTurkish => !string.Equals(SelectedLanguage, "en-US", StringComparison.OrdinalIgnoreCase);

    public bool IsBusy => IsDeploying || IsDownloading || IsUninstalling || IsUpdatingSoftware || _isImportingData || _isReadingInstallers;

    public string EffectiveSoftwareLanguage =>
        string.Equals(SelectedSoftwareLanguageOption.CultureCode, AutoSoftwareLanguageCode, StringComparison.OrdinalIgnoreCase)
            ? SelectedLanguage
            : SelectedSoftwareLanguageOption.CultureCode;

    // Compact, clean top-bar UAC / Entra ID badge
    public string EnvironmentJoinBadgeText
    {
        get
        {
            if (EnvironmentInfo.IsElevated)
            {
                return IsTurkish ? "Yönetici Aktif" : "Admin Active";
            }

            return EnvironmentInfo.JoinType switch
            {
                "EntraIdJoined" => IsTurkish ? "Entra ID" : "Entra ID",
                "HybridEntraAd" => IsTurkish ? "Hibrit AD" : "Hybrid AD",
                "ActiveDirectory" => IsTurkish ? "Kurumsal AD" : "Domain AD",
                _ => _localization.GetString("Status.Elevation.Standard")
            };
        }
    }

    // Toast Notification Properties
    public bool IsToastVisible { get => _isToastVisible; private set => SetProperty(ref _isToastVisible, value); }
    public string ToastTitle { get => _toastTitle; private set => SetProperty(ref _toastTitle, value); }
    public string ToastMessage { get => _toastMessage; private set => SetProperty(ref _toastMessage, value); }
    public bool IsToastError
    {
        get => _isToastError;
        private set
        {
            if (SetProperty(ref _isToastError, value))
            {
                OnPropertyChanged(nameof(IsToastSuccess));
            }
        }
    }
    public bool IsToastSuccess => !IsToastError;
    public string ToastActionLabel
    {
        get => _toastActionLabel;
        private set
        {
            if (SetProperty(ref _toastActionLabel, value))
            {
                OnPropertyChanged(nameof(HasToastAction));
            }
        }
    }
    public bool HasToastAction => !string.IsNullOrWhiteSpace(ToastActionLabel) && _toastActionCallback is not null;

    // Progress & Busy Flags
    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (SetProperty(ref _isDownloading, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                RefreshCommandStates();
            }
        }
    }

    public bool IsUninstalling
    {
        get => _isUninstalling;
        private set
        {
            if (SetProperty(ref _isUninstalling, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                RefreshCommandStates();
            }
        }
    }

    public bool IsDeploying
    {
        get => _isDeploying;
        private set
        {
            if (SetProperty(ref _isDeploying, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                RefreshCommandStates();
            }
        }
    }

    public double DownloadProgressPercent { get => _downloadProgressPercent; private set => SetProperty(ref _downloadProgressPercent, value); }
    public string DownloadStatusText { get => _downloadStatusText; private set => SetProperty(ref _downloadStatusText, value); }
    public double ProgressPercent
    {
        get => _progressPercent;
        private set
        {
            if (SetProperty(ref _progressPercent, value))
            {
            }
        }
    }
    public string DeploymentElapsedText { get => _deploymentElapsedText; private set => SetProperty(ref _deploymentElapsedText, value); }
    public string StatusBannerText { get => _statusBannerText; private set => SetProperty(ref _statusBannerText, value); }
    public bool RebootRecommended { get => _rebootRecommended; private set => SetProperty(ref _rebootRecommended, value); }
    public string UpdateBannerText { get => _updateBannerText; private set => SetProperty(ref _updateBannerText, value); }
    public bool HasPendingUpdates { get => _hasPendingUpdates; private set => SetProperty(ref _hasPendingUpdates, value); }

    /// <summary>What the user chose. "System" is stored as is and keeps following Windows.</summary>
    public ThemePreference ThemePreference
    {
        get => _themePreference;
        set
        {
            if (SetProperty(ref _themePreference, value))
            {
                OnPropertyChanged(nameof(FollowsWindowsTheme));
                SaveAppearance();
                NotifyThemeShown();
            }
        }
    }

    /// <summary>The two pictures always mark what is on screen; choosing the other one ends following Windows.</summary>
    public bool IsLightThemeChosen { get => !IsDarkTheme; set => ChooseTheme(value, ThemePreference.Light); }
    public bool IsDarkThemeChosen { get => IsDarkTheme; set => ChooseTheme(value, ThemePreference.Dark); }

    public bool FollowsWindowsTheme
    {
        get => ThemePreference == ThemePreference.System;
        set => ThemePreference = value ? ThemePreference.System : IsDarkTheme ? ThemePreference.Dark : ThemePreference.Light;
    }

    public bool IsDarkTheme => ThemeResolver.IsDark(ThemePreference, _windowsIsDark);

    public void UpdateWindowsTheme(bool isDark)
    {
        if (_windowsIsDark == isDark) return;
        _windowsIsDark = isDark;
        NotifyThemeShown();
    }

    private void NotifyThemeShown()
    {
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsLightThemeChosen));
        OnPropertyChanged(nameof(IsDarkThemeChosen));
    }

    private void ChooseTheme(bool chosen, ThemePreference preference)
    {
        if (chosen && IsDarkTheme != (preference == ThemePreference.Dark)) ThemePreference = preference;
    }

    // Navigation
    public int SelectedNavIndex
    {
        get => _selectedNavIndex;
        set
        {
            RecordUserInteractionForAdminSession();
            if (IsDeploying && value != AppPage.Setup) return;
            if (_selectedNavIndex == AppPage.Sets && value != AppPage.Sets && HasUnsavedSet)
            {
                LeaveSetThen(() => GoToPage(value), nameof(SelectedNavIndex));
                return;
            }

            if (SetProperty(ref _selectedNavIndex, value)) OnPageChanged();
        }
    }

    private void GoToPage(int page) => SelectedNavIndex = page;

    public int SelectedCatalogTabIndex
    {
        get => _selectedCatalogTabIndex;
        set
        {
            if (!SetProperty(ref _selectedCatalogTabIndex, value)) return;
            OnPropertyChanged(nameof(IsSoftwareListOpen));
            OnPropertyChanged(nameof(IsSoftwareSourceOpen));
            OnPropertyChanged(nameof(SoftwareSourceTitle));
        }
    }

    /// <summary>The software page shows either the list (0) or one of the sources that add to it (1-4).</summary>
    public bool IsSoftwareListOpen => SelectedCatalogTabIndex == 0;
    public bool IsSoftwareSourceOpen => !IsSoftwareListOpen;
    public string SoftwareSourceTitle => SelectedCatalogTabIndex switch
    {
        1 => L["Software.Title.Folder"],
        2 => L["Software.Title.Online"],
        3 => L["Software.Title.Nas"],
        4 => L["Software.Title.Details"],
        _ => string.Empty
    };

    /// <summary>0: past installations, 1: raw records.</summary>
    public int SelectedHistoryTabIndex
    {
        get => _selectedHistoryTabIndex;
        set => SetProperty(ref _selectedHistoryTabIndex, value);
    }

    public int SelectedSettingsTabIndex
    {
        get => _selectedSettingsTabIndex;
        set => SetProperty(ref _selectedSettingsTabIndex, value);
    }

    public AppLanguageOption SelectedAppLanguageOption
    {
        get => _selectedAppLanguageOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedAppLanguageOption, value))
            {
                SelectedLanguage = value.CultureCode;
            }
        }
    }

    public SoftwareLanguageOption SelectedSoftwareLanguageOption
    {
        get => _selectedSoftwareLanguageOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedSoftwareLanguageOption, value))
            {
                OnPropertyChanged(nameof(EffectiveSoftwareLanguage));
                if (SelectedNavIndex == AppPage.Setup && _isSetupChosen && SelectedPackageCount > 0)
                {
                    EvaluatePreFlightQuietly();
                }
            }
        }
    }

    public LocalizedEnumOption<InstallMode> SelectedInstallModeOption
    {
        get => _selectedInstallModeOption;
        set
        {
            if (!CanChangeInstallMode) return;
            if (value is not null && SetProperty(ref _selectedInstallModeOption, value))
            {
                _selectedInstallMode = value.Value;
                OnPropertyChanged(nameof(SelectedInstallMode));
                if (SelectedNavIndex == AppPage.Setup && _isSetupChosen && SelectedPackageCount > 0)
                {
                    EvaluatePreFlightQuietly();
                }
            }
        }
    }

    public InstallMode SelectedInstallMode
    {
        get => _selectedInstallMode;
        set
        {
            if (SetProperty(ref _selectedInstallMode, value))
            {
                var opt = InstallModeOptions.FirstOrDefault(o => o.Value == value);
                if (opt is not null)
                {
                    _selectedInstallModeOption = opt;
                    OnPropertyChanged(nameof(SelectedInstallModeOption));
                }
            }
        }
    }

    public LocalizedEnumOption<UpdatePolicy> SelectedDefaultUpdatePolicyOption
    {
        get => _selectedDefaultUpdatePolicyOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedDefaultUpdatePolicyOption, value))
            {
                _defaultUpdatePolicy = value.Value;
                OnPropertyChanged(nameof(DefaultUpdatePolicy));
            }
        }
    }

    public UpdatePolicy DefaultUpdatePolicy
    {
        get => _defaultUpdatePolicy;
        set
        {
            if (SetProperty(ref _defaultUpdatePolicy, value))
            {
                var opt = UpdatePolicyOptions.FirstOrDefault(o => o.Value == value);
                if (opt is not null)
                {
                    _selectedDefaultUpdatePolicyOption = opt;
                    OnPropertyChanged(nameof(SelectedDefaultUpdatePolicyOption));
                }
            }
        }
    }

    public LocalizedEnumOption<UpdatePolicy> SelectedEditPkgUpdatePolicyOption
    {
        get => _selectedEditPkgUpdatePolicyOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedEditPkgUpdatePolicyOption, value))
            {
                _editPkgUpdatePolicy = value.Value;
                OnPropertyChanged(nameof(EditPkgUpdatePolicy));
            }
        }
    }

    public UpdatePolicy EditPkgUpdatePolicy
    {
        get => _editPkgUpdatePolicy;
        set
        {
            if (SetProperty(ref _editPkgUpdatePolicy, value))
            {
                var opt = UpdatePolicyOptions.FirstOrDefault(o => o.Value == value);
                if (opt is not null)
                {
                    _selectedEditPkgUpdatePolicyOption = opt;
                    OnPropertyChanged(nameof(SelectedEditPkgUpdatePolicyOption));
                }
            }
        }
    }

    public LocalizedEnumOption<FolderImportMode> SelectedFolderImportModeOption
    {
        get => _selectedFolderImportModeOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedFolderImportModeOption, value))
            {
                OnPropertyChanged(nameof(IsCopyToTargetFolderMode));
            }
        }
    }

    public bool IsCopyToTargetFolderMode => _selectedFolderImportModeOption.Value == FolderImportMode.CopyToTargetFolder;

    public string SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (SetProperty(ref _selectedLanguage, value))
            {
                _localization.SetCulture(value);
                _settings.Language = value;
                var appOpt = AppLanguageOptions.FirstOrDefault(o =>
                    string.Equals(o.CultureCode, value, StringComparison.OrdinalIgnoreCase));
                if (appOpt is not null && _selectedAppLanguageOption != appOpt)
                {
                    _selectedAppLanguageOption = appOpt;
                    OnPropertyChanged(nameof(SelectedAppLanguageOption));
                }

                RefreshLocalizedEnumLabels();
                L.Refresh();
                if (HasPreFlightRun)
                {
                    EvaluatePreFlightQuietly();
                }

                RefreshSetupLanguage();
                RefreshUpdatesLanguage();
                SaveAppearance();
                OnPropertyChanged(string.Empty);
            }
        }
    }

    // Localized UI Labels (100% TR/EN)
    public string NavPreFlight => _localization.GetString("Nav.PreFlight");
    public string NavSettings => _localization.GetString("Nav.Settings");
    public string DepartmentsSubtitle => _localization.GetString("Departments.Subtitle");
    public string CatalogTabMine => _localization.GetString("Catalog.Tab.Mine");
    public string SettingsSubtitle => _localization.GetString("Settings.Subtitle");
    public string SettingsTabGeneral => _localization.GetString("Settings.Tab.General");
    public string SettingsTabSecurity => _localization.GetString("Settings.Tab.Security");
    public string SettingsTabAdminLock => _localization.GetString("Settings.Tab.AdminLock");
    public string SettingsTabAbout => _localization.GetString("Settings.Tab.About");
    public string ThemeSystemLabel => _localization.GetString("Theme.System");
    public string ThemeDarkLabel => _localization.GetString("Theme.Dark");
    public string ThemeLightLabel => _localization.GetString("Theme.Light");
    public string RebootRecommendedText => _localization.GetString("Label.RebootRecommended");
    public string LabelSelectAll => _localization.GetString("Action.SelectAll");
    public string LabelClearSelection => _localization.GetString("Action.ClearSelection");
    public string LabelScanInstalled => _localization.GetString("Action.ScanInstalled");
    public string LabelCheckUpdates => _localization.GetString("Action.CheckUpdates");
    public string LabelDownloadUpdate => _localization.GetString("Action.DownloadUpdate");
    public string LabelNewProfile => _localization.GetString("Action.NewProfile");
    public string LabelSaveProfile => _localization.GetString("Action.SaveProfile");
    public string LabelDeleteProfile => _localization.GetString("Action.DeleteProfile");
    public string LabelNewPackage => _localization.GetString("Action.NewPackage");
    public string LabelSavePackage => _localization.GetString("Action.SavePackage");
    public string LabelExportReports => _localization.GetString("Action.ExportReports");
    public string LabelSaveSettings => _localization.GetString("Action.SaveSettings");
    public string LabelApplyProfile => _localization.GetString("Action.ApplyProfile");
    public string LabelInstallMode => _localization.GetString("Label.InstallMode");
    public string LabelTargetDrive => _localization.GetString("Label.TargetDrive");
    public string LabelUpdatePolicy => _localization.GetString("Label.UpdatePolicy");
    public string LabelSourcePath => _localization.GetString("Label.SourcePath");
    public string LabelCachePath => _localization.GetString("Label.CachePath");
    public string LabelRequireSha256 => _localization.GetString("Label.RequireSha256");
    public string LabelRequireAuthenticode => _localization.GetString("Label.RequireAuthenticode");
    public string LabelAllowOnlineFallback => _localization.GetString("Label.AllowOnlineFallback");
    public string LabelEnableWinGet => _localization.GetString("Label.EnableWinGet");
    public string ColSelect => _localization.GetString("Col.Select");
    public string ColPackage => _localization.GetString("Col.Package");
    public string ColVersion => _localization.GetString("Col.Version");
    public string ColCategory => _localization.GetString("Col.Category");
    public string ColLocalStatus => _localization.GetString("Col.LocalStatus");
    public string ColInstalled => _localization.GetString("Col.Installed");
    public string ColPassed => _localization.GetString("Col.Passed");
    public string ColDetails => _localization.GetString("Col.Details");
    public string ColExitCode => _localization.GetString("Col.ExitCode");
    public string ColTime => _localization.GetString("Col.Time");
    public string ColSeverity => _localization.GetString("Col.Severity");
    public string ColOperation => _localization.GetString("Col.Operation");

    public async Task InitializeAsync()
    {
        if (!await PrepareInstalledDataAsync().ConfigureAwait(true))
        {
            System.Windows.Application.Current.Shutdown();
            return;
        }

        if (await TryInitializeFromAdminLockAsync().ConfigureAwait(true))
        {
            OnSetupDataLoaded();
            SaveAppearance();
            await LoadDeploymentHistoryAsync().ConfigureAwait(true);
            return;
        }

        _settings = await _configurationService.LoadOrCreateAsync(_settingsFilePath).ConfigureAwait(true);
        _folders.EnsureUserCatalog();
        ApplySettingsObjectToUi(_settings);

        var catalogPath = ResolveDataPath(_settings.CatalogFilePath);
        var profilesPath = ResolveDataPath(_settings.ProfilesFilePath);

        if (File.Exists(catalogPath) && File.Exists(profilesPath))
        {
            var overridePath = string.IsNullOrWhiteSpace(_settings.LocalOverrideCatalogPath)
                ? null
                : ResolveDataPath(_settings.LocalOverrideCatalogPath);

            SoftwareCatalog loadedCatalog;
            DepartmentProfileCatalog loadedProfiles;
            try
            {
                var validation = await _catalogService.LoadAndValidateAsync(catalogPath, profilesPath, overridePath).ConfigureAwait(true);
                loadedCatalog = validation.SoftwareCatalog;
                loadedProfiles = validation.ProfileCatalog;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                AppendUiLog("Uyarı", "KatalogKurtarma", "-", $"Katalog/paket bütünlük uyarısı tespit edildi ({ex.Message}); geçersiz referanslar ayıklanarak güvenli yükleme yapılıyor.");
                try
                {
                    (loadedCatalog, loadedProfiles) = await _catalogService.RecoverAsync(catalogPath, profilesPath).ConfigureAwait(true);
                }
                catch (Exception blocked) when (blocked is IOException or UnauthorizedAccessException)
                {
                    // Going on with an empty list would replace the user's sets at the next save.
                    System.Windows.MessageBox.Show(string.Format(System.Globalization.CultureInfo.InvariantCulture, L["Error.FilesInUse"], SecretRedactor.Redact(blocked.Message)), "RolloutBay", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    System.Windows.Application.Current.Shutdown();
                    return;
                }
            }

            await LoadCatalogAndProfilesIntoUiAsync(loadedCatalog, loadedProfiles).ConfigureAwait(true);
            AppendUiLog("Bilgi", "KatalogYükleme", "-", $"{AllPackages.Count} yazılım ve {AllProfiles.Count} paket yüklendi.");
        }

        OnSetupDataLoaded();
        SaveAppearance();
        await LoadDeploymentHistoryAsync().ConfigureAwait(true);
    }

    private void ShowToast(string title, string message, bool isError = false, string? actionLabel = null, Action? actionCallback = null)
    {
        ToastTitle = title;
        ToastMessage = message;
        IsToastError = isError;
        _toastActionCallback = actionCallback;
        ToastActionLabel = actionLabel ?? string.Empty;
        IsToastVisible = true;

        if (_toastAutoDismissTimer is not null)
        {
            _toastAutoDismissTimer.Stop();
            _toastAutoDismissTimer.Interval = isError || !string.IsNullOrWhiteSpace(actionLabel)
                ? TimeSpan.FromSeconds(10)
                : TimeSpan.FromSeconds(6);
            _toastAutoDismissTimer.Start();
        }
    }

    private void DismissToast()
    {
        _toastAutoDismissTimer?.Stop();
        IsToastVisible = false;
    }

    private void HandleUnexpectedCommandException(Exception ex)
    {
        var safeMsg = LocalizeErrorText(SecretRedactor.Redact(ex.Message));
        StatusBannerText = IsTurkish ? $"İşlem hatası: {safeMsg}" : $"Operation error: {safeMsg}";
        ShowToast(
            IsTurkish ? "İşlem Tamamlanamadı" : "Operation Failed",
            safeMsg,
            isError: true);
        AppendUiLog("Hata", "KomutHatası", "-", safeMsg);
    }

    private void AppendUiLog(string severity, string operation, string packageId, string message)
    {
        LogRows.Insert(0, new UiLogRow(
            DateTimeOffset.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            severity,
            operation,
            packageId,
            SecretRedactor.Redact(message)));

        while (LogRows.Count > MaxUiLogRows)
        {
            LogRows.RemoveAt(LogRows.Count - 1);
        }

        ApplyLogFilter();
    }

    private void RefreshCommandStates()
    {
        ScanInstalledCommand.RaiseCanExecuteChanged();
        ScanLocalSourceCommand.RaiseCanExecuteChanged();
        CheckUpdatesCommand.RaiseCanExecuteChanged();
        DownloadPackageUpdateCommand.RaiseCanExecuteChanged();
        DownloadSinglePackageCommand.RaiseCanExecuteChanged();
        SaveProfileCommand.RaiseCanExecuteChanged();
        DuplicateProfileCommand.RaiseCanExecuteChanged();
        ApplyDepartmentTemplateCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        SavePackageCommand.RaiseCanExecuteChanged();
        RemovePackageCommand.RaiseCanExecuteChanged();
        RemovePackageDirectCommand.RaiseCanExecuteChanged();
        UninstallPackageCommand.RaiseCanExecuteChanged();
        ImportOnlineEntryCommand.RaiseCanExecuteChanged();
        RemoveOnlineEntryCommand.RaiseCanExecuteChanged();
        BrowseLocalInstallerCommand.RaiseCanExecuteChanged();
        BrowseFolderImportSourceCommand.RaiseCanExecuteChanged();
        BrowseFolderCopyTargetCommand.RaiseCanExecuteChanged();
        ScanLocalFolderCommand.RaiseCanExecuteChanged();
        ImportSelectedFolderPackagesCommand.RaiseCanExecuteChanged();
        ImportNasPackagesCommand.RaiseCanExecuteChanged();
        SearchOnlineDatabaseCommand.RaiseCanExecuteChanged();
        ResetOnlineCatalogCommand.RaiseCanExecuteChanged();
        ApplyStarterBundleCommand.RaiseCanExecuteChanged();
        RunPreFlightCommand.RaiseCanExecuteChanged();
        SaveSettingsCommand.RaiseCanExecuteChanged();
        ExportConfigBundleCommand.RaiseCanExecuteChanged();
        ImportConfigBundleMergeCommand.RaiseCanExecuteChanged();
        ImportConfigBundleReplaceCommand.RaiseCanExecuteChanged();
        LockAdminSessionCommand?.RaiseCanExecuteChanged();
        SaveAdminLockRulesCommand?.RaiseCanExecuteChanged();
        TopBarAdminLockActionCommand?.RaiseCanExecuteChanged();
        SetupPrimaryCommand?.RaiseCanExecuteChanged();
        OpenManagementCommand?.RaiseCanExecuteChanged();
        ChangeSetCommand?.RaiseCanExecuteChanged();
        OpenUpdatesCommand?.RaiseCanExecuteChanged();
        CheckSoftwareUpdatesCommand?.RaiseCanExecuteChanged();
        InstallUpdatesCommand?.RaiseCanExecuteChanged();
        IgnoreUpdateCommand?.RaiseCanExecuteChanged();
        SaveUpdateInstructionCommand?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(ShowUpdatesPill));
    }

    private string SameLanguageLabel() =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, _localization.GetString("Setup.Language.Same"), IsTurkish ? "Türkçe" : "English");

    private void RefreshLocalizedEnumLabels()
    {
        foreach (var opt in InstallModeOptions)
        {
            opt.Label = opt.Value switch
            {
                InstallMode.HybridOfflineFirst => _localization.GetString("Mode.HybridOfflineFirst"),
                InstallMode.OfflineOnly => _localization.GetString("Mode.OfflineOnly"),
                InstallMode.OnlineOnly => _localization.GetString("Mode.OnlineOnly"),
                _ => opt.Value.ToString()
            };
        }

        foreach (var opt in UpdatePolicyOptions)
        {
            opt.Label = opt.Value switch
            {
                UpdatePolicy.AskBeforeDownload => _localization.GetString("UpdatePolicy.AskBeforeDownload"),
                UpdatePolicy.AutoDownload => _localization.GetString("UpdatePolicy.AutoDownload"),
                UpdatePolicy.ManualOnly => _localization.GetString("UpdatePolicy.ManualOnly"),
                _ => opt.Value.ToString()
            };
        }

        foreach (var opt in FolderImportModeOptions)
        {
            opt.Label = opt.Value == FolderImportMode.UseExistingLocation
                ? (IsTurkish ? "Bulunduğu klasörde kalsın" : "Keep in their folder")
                : (IsTurkish ? "Başka bir klasöre kopyala" : "Copy to another folder");
        }

        foreach (var opt in CatalogStatusFilterOptions)
        {
            opt.Label = opt.Value switch
            {
                CatalogStatusFilter.All => IsTurkish ? "Durum: Tümü" : "Status: All",
                CatalogStatusFilter.Selected => IsTurkish ? "Seçili Olanlar" : "Selected Only",
                CatalogStatusFilter.Installed => IsTurkish ? "Cihazda Kurulu" : "Installed",
                CatalogStatusFilter.NotInstalled => IsTurkish ? "Kurulu Değil" : "Not Installed",
                CatalogStatusFilter.HasUpdate => IsTurkish ? "Güncelleme Var" : "Update Available",
                _ => opt.Value.ToString()
            };
        }

        foreach (var opt in LogSeverityFilterOptions)
        {
            opt.Label = opt.Value switch
            {
                LogSeverityFilter.All => IsTurkish ? "Seviye: Tümü" : "Level: All",
                LogSeverityFilter.Info => IsTurkish ? "Bilgi" : "Info",
                LogSeverityFilter.Warning => IsTurkish ? "Uyarı" : "Warning",
                LogSeverityFilter.Error => IsTurkish ? "Hata" : "Error",
                _ => opt.Value.ToString()
            };
        }

        if (SoftwareLanguageOptions.Count > 0)
        {
            SoftwareLanguageOptions[0].DisplayLabel = SameLanguageLabel();
        }

        foreach (var opt in IdleTimeoutOptions)
        {
            opt.Label = opt.Minutes switch
            {
                0 => IsTurkish ? "Kapalı (Manuel Kilitle)" : "Off (Manual Lock)",
                10 => IsTurkish ? "10 dakika (Önerilen)" : "10 minutes (Recommended)",
                _ => IsTurkish ? $"{opt.Minutes} dakika" : $"{opt.Minutes} minutes"
            };
        }

        if (PassphraseStrengthScore == 0) ResetPassphraseStrengthPreview();
        foreach (var pkg in AllPackages) pkg.SetCulture(IsTurkish);
        foreach (var profile in AllProfiles) profile.SetCulture(IsTurkish);
        if (!HasUnsavedSet) LoadProfileIntoEditor(SelectedProfileForEdit);
        OnPropertyChanged(nameof(SetIconChoices));
        OnPropertyChanged(nameof(EditSetIcon));
        OnPropertyChanged(nameof(SetEditorTitle));
        OnPropertyChanged(nameof(SetStateText));
        foreach (var drive in AvailableDrives) drive.SetCulture(IsTurkish);
        foreach (var online in _allOnlineCatalogRows) online.SetCulture(IsTurkish);
        RefreshProfileSummaries();

        if (!IsBusy && (StatusBannerText.StartsWith("Hazır", StringComparison.OrdinalIgnoreCase)
            || StatusBannerText.StartsWith("Local ready", StringComparison.OrdinalIgnoreCase)
            || StatusBannerText.Equals("Ready", StringComparison.OrdinalIgnoreCase)))
        {
            StatusBannerText = IsTurkish
                ? $"Hazır dosya: {LocalReadyCount} / {TotalPackageCount}"
                : $"Local ready: {LocalReadyCount} / {TotalPackageCount}";
        }
    }

    private void OpenSafeExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var allowedHost = string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "www.linkedin.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "linkedin.com", StringComparison.OrdinalIgnoreCase);

        if (!allowedHost) return;

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowToast(IsTurkish ? "Bağlantı Açılamadı" : "Cannot Open Link", ex.Message, isError: true);
        }
    }

    private string ResolveWritableFolder(string configuredPath)
    {
        var preferred = ResolveDataPath(string.IsNullOrWhiteSpace(configuredPath) ? "installers" : configuredPath);
        try
        {
            Directory.CreateDirectory(preferred);
            var probe = Path.Combine(preferred, $".rb-probe-{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return preferred;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            var fallback = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "RolloutBay",
                "Cache");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    private static string SanitizeId(string input)
    {
        var chars = input.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var result = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(result) ? $"item-{Guid.NewGuid():N}"[..12] : result;
    }

    private static InstallerType GuessInstallerType(string relativePath)
    {
        var ext = Path.GetExtension(relativePath).ToLowerInvariant();
        return ext switch
        {
            ".msi" => InstallerType.Msi,
            ".msix" or ".msixbundle" or ".appx" => InstallerType.MsixBundle,
            ".ps1" => InstallerType.PowerShellScript,
            _ => InstallerType.ExeCustom
        };
    }

    private string ResolveDataPath(string path) => _folders.ResolveData(path);

    public void Dispose()
    {
        ForgetSetKeys();
        _toastAutoDismissTimer?.Stop();
        _deploymentElapsedTimer?.Stop();
        _idleAutoLockTimer?.Stop();
        NasConnectionService.DisconnectAll();
        _adminLockService?.Dispose();
        _deploymentCts?.Cancel();
        _deploymentCts?.Dispose();
        _updatesCts?.Cancel();
        _updatesCts?.Dispose();
        _liveDetailsCts?.Cancel();
        _liveDetailsCts?.Dispose();
        _iconLoadCts.Cancel();
        _iconLoadCts.Dispose();
        _updateDetailsCts?.Cancel();
        _vulnerabilities.Dispose();
        _iconService.Dispose();
    }
}
