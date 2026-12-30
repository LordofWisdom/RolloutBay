using System.Windows.Media;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Deployment;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Desktop.Services;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Desktop.ViewModels;

public enum CatalogStatusFilter
{
    All = 0,
    Selected = 1,
    Installed = 2,
    NotInstalled = 3,
    HasUpdate = 4
}

public enum LogSeverityFilter
{
    All = 0,
    Info = 1,
    Warning = 2,
    Error = 3
}

public sealed class LocalizedEnumOption<T> : ObservableObject where T : struct, Enum
{
    private string _label;

    public T Value { get; }

    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    public LocalizedEnumOption(T value, string label)
    {
        Value = value;
        _label = label;
    }

    public override string ToString() => Label;
}

public sealed class AppLanguageOption : ObservableObject
{
    public string CultureCode { get; }

    public string DisplayLabel { get; }

    public AppLanguageOption(string cultureCode, string displayLabel)
    {
        CultureCode = cultureCode;
        DisplayLabel = displayLabel;
    }

    public override string ToString() => DisplayLabel;
}

public sealed class SoftwareLanguageOption : ObservableObject
{
    private string _displayLabel;

    public string CultureCode { get; }

    public string DisplayLabel
    {
        get => _displayLabel;
        set => SetProperty(ref _displayLabel, value);
    }

    public SoftwareLanguageOption(string cultureCode, string displayLabel)
    {
        CultureCode = cultureCode;
        _displayLabel = displayLabel;
    }

    public override string ToString() => DisplayLabel;
}

public sealed class OnlineCatalogRowViewModel : ObservableObject
{
    private bool _isInCatalog;
    private bool _isTurkish = true;
    private ImageSource? _appIcon;
    private bool _isLoadingLiveDetails;
    private string? _livePublisherOverride;
    private string? _liveSummaryOverride;
    private string? _liveLicenseOverride;
    private string? _liveHomepageOverride;

    public OnlineCatalogEntry Entry { get; }

    public string WingetId => Entry.WingetId;

    public string DisplayName => Entry.DisplayName;

    public string Vendor => _livePublisherOverride ?? Entry.Vendor;

    public string Version => Entry.Version;

    public string VersionBadge =>
        string.Equals(Entry.Version, "Latest", StringComparison.OrdinalIgnoreCase)
            ? (_isTurkish ? "En Güncel" : "Latest")
            : $"v{Entry.Version}";

    public string Category => Entry.Category;

    public string CategoryLabel => FilterLabels.Display(Category, _isTurkish);

    public string SourceLabel => Entry.SourceLabel;

    public string LanguageDisplay => Entry.LanguageDisplay;

    public string PricingTier => Entry.PricingDisplay;

    /// <summary>
    /// Crisp, zero-truncation badge label for DataGrid rows (full details live in the Inspector).
    /// </summary>
    public string PricingBadgeShort =>
        IsOpenSourceFree ? (_isTurkish ? "Açık Kaynak" : "Open Source")
        : IsFreeware ? (_isTurkish ? "Ücretsiz" : "Free")
        : IsFreemium ? "Freemium"
        : IsPaidLicense ? (_isTurkish ? "Ticari Lisans" : "Commercial")
        : PricingTier;

    public string VendorAndCategoryLine =>
        string.IsNullOrWhiteSpace(Vendor) ? CategoryLabel : $"{Vendor} · {CategoryLabel}";

    public string ShortLicense => Entry.ShortLicenseDisplay;

    public string LicenseType => _liveLicenseOverride ?? Entry.LicenseDisplay;

    public string Summary => _liveSummaryOverride ?? Entry.SummaryDisplay;

    public string HomepageUrl => _liveHomepageOverride ?? Entry.HomepageUrl ?? string.Empty;

    public bool HasHomepage => !string.IsNullOrWhiteSpace(HomepageUrl);

    public string Monogram { get; }

    public SolidColorBrush BrandBrush { get; }

    public ImageSource? AppIcon
    {
        get => _appIcon;
        set
        {
            if (SetProperty(ref _appIcon, value))
            {
                OnPropertyChanged(nameof(HasAppIcon));
                OnPropertyChanged(nameof(ShowMonogram));
            }
        }
    }

    public bool HasAppIcon => _appIcon is not null;

    public bool ShowMonogram => _appIcon is null;

    public bool IsLoadingLiveDetails
    {
        get => _isLoadingLiveDetails;
        set => SetProperty(ref _isLoadingLiveDetails, value);
    }

    public bool IsOpenSourceFree =>
        PricingTier.Contains("Açık Kaynak", StringComparison.OrdinalIgnoreCase);

    public bool IsFreeware =>
        !IsOpenSourceFree && PricingTier.Equals("Ücretsiz", StringComparison.OrdinalIgnoreCase);

    public bool IsFreemium =>
        PricingTier.Contains("Freemium", StringComparison.OrdinalIgnoreCase);

    public bool IsPaidLicense =>
        PricingTier.Contains("Ücretli", StringComparison.OrdinalIgnoreCase)
        || PricingTier.Contains("Kurumsal", StringComparison.OrdinalIgnoreCase);

    public bool IsRepoNeutralBadge =>
        !IsOpenSourceFree && !IsFreeware && !IsFreemium && !IsPaidLicense;

    public bool IsInCatalog
    {
        get => _isInCatalog;
        set
        {
            if (SetProperty(ref _isInCatalog, value))
            {
                OnPropertyChanged(nameof(IsNotInCatalog));
            }
        }
    }

    public bool IsNotInCatalog => !IsInCatalog;

    public void SetCulture(bool isTurkish)
    {
        if (_isTurkish == isTurkish) return;
        _isTurkish = isTurkish;
        OnPropertyChanged(nameof(VersionBadge));
        OnPropertyChanged(nameof(PricingBadgeShort));
        OnPropertyChanged(nameof(CategoryLabel));
        OnPropertyChanged(nameof(VendorAndCategoryLine));
    }

    public OnlineCatalogRowViewModel(OnlineCatalogEntry entry, bool isInCatalog)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _isInCatalog = isInCatalog;
        Monogram = AppIconService.ComputeMonogram(entry.DisplayName);
        BrandBrush = AppIconService.CreateFrozenBrush(entry.BrandColorHex);
    }

    public void ApplyLiveDetails(LiveWinGetPackageDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (!string.IsNullOrWhiteSpace(details.Publisher))
        {
            _livePublisherOverride = details.Publisher;
            OnPropertyChanged(nameof(Vendor));
            OnPropertyChanged(nameof(VendorAndCategoryLine));
        }

        if (!string.IsNullOrWhiteSpace(details.Description))
        {
            _liveSummaryOverride = details.Description;
            OnPropertyChanged(nameof(Summary));
        }

        if (!string.IsNullOrWhiteSpace(details.License))
        {
            _liveLicenseOverride = string.IsNullOrWhiteSpace(details.Pricing)
                ? details.License
                : $"{details.License} ({details.Pricing})";
            OnPropertyChanged(nameof(LicenseType));
        }
        else if (!string.IsNullOrWhiteSpace(details.Pricing))
        {
            _liveLicenseOverride = details.Pricing;
            OnPropertyChanged(nameof(LicenseType));
        }

        if (!string.IsNullOrWhiteSpace(details.HomepageUrl))
        {
            _liveHomepageOverride = details.HomepageUrl;
            OnPropertyChanged(nameof(HomepageUrl));
            OnPropertyChanged(nameof(HasHomepage));
        }
    }
}

public sealed class PreFlightRowViewModel
{
    public PreFlightCheckItem Item { get; }

    public string Title { get; }

    public string TargetName { get; }

    public string StatusLabel { get; }

    public string Message => Item.Message;

    public bool IsPassed => Item.Passed && !Item.IsWarningOnly;

    public bool IsFailed => !Item.Passed && !Item.IsWarningOnly;

    public PreFlightRowViewModel(PreFlightCheckItem item, string title, string targetName, string statusLabel)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        Title = title;
        TargetName = targetName;
        StatusLabel = statusLabel;
    }
}

public enum PackageReadinessKind
{
    ReadyLocal = 0,
    AutoDownload = 1,
    AlreadyInstalled = 2,
    Blocked = 3
}

public sealed class OutcomeRowViewModel : ObservableObject
{
    private string _statusLabel;
    private string _message;
    private bool _isSucceeded;
    private bool _isSkipped;
    private bool _isFailed;
    private bool _isUninstalled;
    private bool _canUninstall;

    public InstallOutcome Model { get; }

    public string PackageId => Model.PackageId;

    public string PackageName => Model.PackageName;

    public string StatusLabel
    {
        get => _statusLabel;
        private set => SetProperty(ref _statusLabel, value);
    }

    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    public bool IsSucceeded
    {
        get => _isSucceeded;
        private set => SetProperty(ref _isSucceeded, value);
    }

    public bool IsSkipped
    {
        get => _isSkipped;
        private set => SetProperty(ref _isSkipped, value);
    }

    public bool IsFailed
    {
        get => _isFailed;
        private set => SetProperty(ref _isFailed, value);
    }

    public bool IsUninstalled
    {
        get => _isUninstalled;
        private set => SetProperty(ref _isUninstalled, value);
    }

    public bool CanUninstall
    {
        get => _canUninstall;
        set => SetProperty(ref _canUninstall, value);
    }

    public OutcomeRowViewModel(InstallOutcome model, string statusLabel, string localizedMessage, bool canUninstall = false)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _statusLabel = statusLabel;
        _message = localizedMessage;
        _isSucceeded = model.Status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired;
        _isSkipped = model.Status is InstallStatus.SkippedAlreadyInstalled
            or InstallStatus.SkippedDependencyFailed
            or InstallStatus.SkippedIncompatible
            or InstallStatus.Cancelled;
        _isFailed = model.Status == InstallStatus.Failed;
        _isUninstalled = false;
        _canUninstall = canUninstall;
    }

    public void MarkUninstalled(string statusLabel, string localizedMessage)
    {
        StatusLabel = statusLabel;
        Message = localizedMessage;
        IsSucceeded = false;
        IsSkipped = false;
        IsFailed = false;
        IsUninstalled = true;
        CanUninstall = false;
    }
}

public sealed class PackageItemViewModel : ObservableObject
{
    private PackageDefinition _model;
    private bool _isSelected;
    private bool _isDetectedInstalled;
    private string _detectedVersion = "-";
    private bool _isLocalSourcePresent;
    private bool _hasUpdateAvailable;
    private string _updateStatusText = "Denetlenmedi";
    private string _liveMessage = string.Empty;
    private ImageSource? _appIcon;
    private SolidColorBrush _brandBrush = AppIconService.CreateFrozenBrush(null);
    private bool _isTurkish = true;
    private string _summaryText = string.Empty;

    public PackageDefinition Model
    {
        get => _model;
        set
        {
            if (SetProperty(ref _model, value))
            {
                OnPropertyChanged(nameof(Id));
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(Monogram));
                OnPropertyChanged(nameof(Vendor));
                OnPropertyChanged(nameof(Version));
                OnPropertyChanged(nameof(Category));
                OnPropertyChanged(nameof(CategoryLabel));
                OnPropertyChanged(nameof(VersionLabel));
                OnPropertyChanged(nameof(LicenseNoteDisplay));
                OnPropertyChanged(nameof(InstallerTypeLabel));
                OnPropertyChanged(nameof(OriginBadge));
                OnPropertyChanged(nameof(AllowOnlineUpdateCheck));
                OnPropertyChanged(nameof(CanDownloadOnline));
                OnPropertyChanged(nameof(ShowDownloadButton));
            }
        }
    }

    public string Monogram => AppIconService.ComputeMonogram(DisplayName);

    public SolidColorBrush BrandBrush
    {
        get => _brandBrush;
        set => SetProperty(ref _brandBrush, value);
    }

    public ImageSource? AppIcon
    {
        get => _appIcon;
        set
        {
            if (SetProperty(ref _appIcon, value))
            {
                OnPropertyChanged(nameof(HasAppIcon));
                OnPropertyChanged(nameof(ShowMonogram));
            }
        }
    }

    public bool HasAppIcon => _appIcon is not null;

    public bool ShowMonogram => _appIcon is null;

    public string SummaryText
    {
        get => string.IsNullOrWhiteSpace(_summaryText) ? $"{Vendor} · {CategoryLabel}" : _summaryText;
        set => SetProperty(ref _summaryText, value);
    }

    public string LicenseNoteDisplay =>
        string.IsNullOrWhiteSpace(Model.LicenseNote) ? "Kurumsal / Özel Paket" : Model.LicenseNote;

    public string Id => Model.Id;

    public string DisplayName => Model.DisplayName;

    public string Vendor => Model.Vendor;

    public string Version => Model.Version;

    public string Category => Model.Category;

    public string CategoryLabel => FilterLabels.Display(Category, _isTurkish);

    public string VersionLabel =>
        _isTurkish && string.Equals(Version, "Latest", StringComparison.OrdinalIgnoreCase) ? "En güncel" : Version;

    public string InstallerTypeLabel => Model.InstallerType switch
    {
        InstallerType.Msi => _isTurkish ? "MSI Paketi" : "MSI package",
        InstallerType.ExeCustom => _isTurkish ? "EXE Kurulum" : "EXE installer",
        InstallerType.MsixBundle => _isTurkish ? "MSIX / Mağaza" : "MSIX / Store",
        InstallerType.Odt => "Office (ODT)",
        InstallerType.PowerShellScript => "PowerShell",
        InstallerType.WinGet => "WinGet",
        _ => Model.InstallerType.ToString()
    };

    public bool AllowOnlineUpdateCheck => Model.Source.AllowOnlineUpdateCheck;

    public bool CanDownloadOnline =>
        Model.Source.AllowOnlineUpdateCheck
        && !string.IsNullOrWhiteSpace(Model.Source.OfficialDownloadUrl);

    public bool ShowDownloadButton =>
        CanDownloadOnline && (!IsLocalSourcePresent || HasUpdateAvailable);

    public string OriginBadge => Model.Source.Origin switch
    {
        PackageOrigin.ManualLocal => !string.IsNullOrWhiteSpace(Model.Source.CustomSourceDirectory)
            ? _isTurkish ? "Yerel klasör" : "Local folder"
            : _isTurkish ? "Elle eklendi" : "Added by hand",
        PackageOrigin.NasImported => _isTurkish ? "Ağ klasörü" : "Network folder",
        PackageOrigin.OnlineWinGet => _isTurkish ? "Yazılım kütüphanesi" : "App library",
        _ => _isTurkish ? "Hazır katalog" : "Built-in catalog"
    };

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsDetectedInstalled
    {
        get => _isDetectedInstalled;
        set
        {
            if (SetProperty(ref _isDetectedInstalled, value))
            {
                OnPropertyChanged(nameof(InstalledBadge));
                OnPropertyChanged(nameof(CanUninstallFromDevice));
                OnPropertyChanged(nameof(IsNotInstalled));
            }
        }
    }

    public bool IsNotInstalled => !IsDetectedInstalled;

    public bool CanUninstallFromDevice => IsDetectedInstalled;

    public string DetectedVersion
    {
        get => _detectedVersion;
        set
        {
            if (SetProperty(ref _detectedVersion, value))
            {
                OnPropertyChanged(nameof(InstalledBadge));
            }
        }
    }

    public string InstalledBadge => IsDetectedInstalled
        ? (string.IsNullOrWhiteSpace(DetectedVersion) || DetectedVersion == "-"
            ? (_isTurkish ? "Kurulu" : "Installed")
            : DetectedVersion)
        : (_isTurkish ? "Kurulu Değil" : "Not Installed");

    public bool IsLocalSourcePresent
    {
        get => _isLocalSourcePresent;
        set
        {
            if (SetProperty(ref _isLocalSourcePresent, value))
            {
                OnPropertyChanged(nameof(LocalSourceBadge));
                OnPropertyChanged(nameof(ShowDownloadButton));
            }
        }
    }

    public string LocalSourceBadge => IsLocalSourcePresent
        ? (_isTurkish ? "Hazır" : "Ready")
        : (_isTurkish ? "Otomatik İndir" : "Auto-Download");

    public void SetCulture(bool isTurkish)
    {
        if (_isTurkish == isTurkish) return;
        _isTurkish = isTurkish;
        OnPropertyChanged(nameof(InstalledBadge));
        OnPropertyChanged(nameof(LocalSourceBadge));
        OnPropertyChanged(nameof(InstallerTypeLabel));
        OnPropertyChanged(nameof(OriginBadge));
        OnPropertyChanged(nameof(CategoryLabel));
        OnPropertyChanged(nameof(VersionLabel));
        OnPropertyChanged(nameof(SummaryText));
    }

    public bool HasUpdateAvailable
    {
        get => _hasUpdateAvailable;
        set
        {
            if (SetProperty(ref _hasUpdateAvailable, value))
            {
                OnPropertyChanged(nameof(ShowDownloadButton));
            }
        }
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        set => SetProperty(ref _updateStatusText, value);
    }

    public PackageItemViewModel(PackageDefinition model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        if (!model.Source.AllowOnlineUpdateCheck)
        {
            _updateStatusText = "Kapalı (Manuel)";
        }
    }
}

public sealed class FolderDiscoveredItemViewModel : ObservableObject
{
    private bool _isSelected = true;
    private string _displayName;
    private string _vendor;
    private string _version;
    private string _category;
    private string _silentArgs;

    public DiscoveredLocalInstaller Model { get; }

    public string FileName => Model.FileName;

    public string RelativePath => Model.RelativePath;

    public string SizeLabel => $"{Model.SizeBytes / (1024.0 * 1024.0):F1} MB";

    public string InstallerTypeLabel => Model.InstallerType switch
    {
        InstallerType.Msi => "MSI",
        InstallerType.MsixBundle => "MSIX",
        InstallerType.PowerShellScript => "PS1",
        _ => "EXE"
    };

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public string Vendor
    {
        get => _vendor;
        set => SetProperty(ref _vendor, value);
    }

    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    public string Category
    {
        get => _category;
        set => SetProperty(ref _category, value);
    }

    public string SilentArgs
    {
        get => _silentArgs;
        set => SetProperty(ref _silentArgs, value);
    }

    public FolderDiscoveredItemViewModel(DiscoveredLocalInstaller model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _displayName = model.DisplayName;
        _vendor = model.Vendor;
        _version = model.Version;
        _category = model.Category;
        _silentArgs = model.SuggestedSilentArgs;
    }
}

public sealed class ProfilePackageToggleItem : ObservableObject
{
    private bool _isIncluded;

    public PackageItemViewModel App { get; }

    public string PackageId => App.Id;

    public string DisplayName => App.DisplayName;

    public string Category => App.Category;

    public bool IsIncluded
    {
        get => _isIncluded;
        set => SetProperty(ref _isIncluded, value);
    }

    public ProfilePackageToggleItem(PackageItemViewModel app, bool isIncluded)
    {
        App = app;
        _isIncluded = isIncluded;
    }
}

public sealed class DepartmentProfileViewModel : ObservableObject
{
    private DepartmentProfile _model;
    private string _assignedSoftwareSummary = string.Empty;
    private bool _isTurkish = true;

    public DepartmentProfile Model
    {
        get => _model;
        set
        {
            if (SetProperty(ref _model, value))
            {
                OnPropertyChanged(nameof(Id));
                OnPropertyChanged(nameof(Name));
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(Category));
                OnPropertyChanged(nameof(Description));
                OnPropertyChanged(nameof(DisplayDescription));
                OnPropertyChanged(nameof(HasDescription));
                OnPropertyChanged(nameof(WorkflowNotes));
                OnPropertyChanged(nameof(VisibleInLockedMode));
                OnPropertyChanged(nameof(IsAdminOnlyProfile));
                OnPropertyChanged(nameof(PackageCount));
                OnPropertyChanged(nameof(PackageCountLabel));
                OnPropertyChanged(nameof(HasPackages));
                OnPropertyChanged(nameof(HasPassword));
                OnPropertyChanged(nameof(IsLocked));
                OnPropertyChanged(nameof(CanBeChosen));
                OnPropertyChanged(nameof(Icon));
            }
        }
    }

    public string Id => Model.Id;

    public string Name => Model.Name;

    public string DisplayName => !_isTurkish && !string.IsNullOrWhiteSpace(Model.NameEn) ? Model.NameEn : Model.Name;

    public string Category => string.IsNullOrWhiteSpace(Model.Category) ? "Genel" : Model.Category;

    public string Description => Model.Description;

    public string DisplayDescription => !_isTurkish && !string.IsNullOrWhiteSpace(Model.DescriptionEn) ? Model.DescriptionEn : Model.Description;

    public bool HasDescription => DisplayDescription.Length > 0;

    public string WorkflowNotes => Model.WorkflowNotes;

    public bool VisibleInLockedMode => Model.VisibleInLockedMode;

    public bool IsAdminOnlyProfile => !Model.VisibleInLockedMode;

    public int PackageCount => Model.PackageIds.Count;

    public bool HasPackages => Model.PackageIds.Count > 0;

    public bool HasPassword => Model.HasPassword;

    /// <summary>Nobody has entered the password yet, so the apps are not known.</summary>
    public bool IsLocked => Model.IsSealed;

    public bool CanBeChosen => HasPackages || IsLocked;

    public string PackageCountLabel => IsLocked
        ? (_isTurkish ? "Şifre gerekli" : "Password needed")
        : _isTurkish
        ? $"{Model.PackageIds.Count} yazılım"
        : (Model.PackageIds.Count == 1 ? "1 app" : $"{Model.PackageIds.Count} apps");

    public void SetCulture(bool isTurkish)
    {
        if (_isTurkish == isTurkish) return;
        _isTurkish = isTurkish;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(DisplayDescription));
        OnPropertyChanged(nameof(PackageCountLabel));
    }

    public SetIconViewModel Icon => SetIconViewModel.For(Model.Icon, Model.Name, Model.Category, _isTurkish);

    public string AssignedSoftwareSummary
    {
        get => _assignedSoftwareSummary;
        set
        {
            if (SetProperty(ref _assignedSoftwareSummary, value))
            {
            }
        }
    }

    public DepartmentProfileViewModel(DepartmentProfile model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
    }
}

public sealed class DriveOptionViewModel : ObservableObject
{
    private bool _isTurkish = true;

    public DriveSafetyAssessment Assessment { get; }

    public override string ToString() => DisplayLabel;

    public string DriveRoot => Assessment.DriveRoot;

    public string VolumeLabel => Assessment.VolumeLabel;

    public string DriveFormat => Assessment.DriveFormat;

    public double FreeGb => Assessment.FreeGb;

    public double TotalGb => Assessment.TotalGb;

    public double UsedPercent => Assessment.UsedPercent;

    public DriveSafetyLevel SafetyLevel => Assessment.SafetyLevel;

    public bool IsBlocked => Assessment.IsBlocked;

    public bool RequiresRiskConfirmation => Assessment.RequiresRiskConfirmation;

    public bool IsSafe => SafetyLevel is DriveSafetyLevel.SafeRecommended or DriveSafetyLevel.SecondaryAllowed;

    public string BadgeText => _isTurkish
        ? Assessment.BadgeText
        : SafetyLevel switch
        {
            DriveSafetyLevel.SafeRecommended => "Recommended · System NTFS",
            DriveSafetyLevel.SecondaryAllowed => "Suitable · Secondary NTFS",
            DriveSafetyLevel.Caution when Assessment.IsOnlyLowOnSpace => "CAUTION · Low Free Space",
            DriveSafetyLevel.Caution => "CAUTION · Special / Risky Volume",
            DriveSafetyLevel.Blocked when Assessment.BadgeText.Contains("Bulut", StringComparison.OrdinalIgnoreCase) => "BLOCKED · Cloud Drive",
            DriveSafetyLevel.Blocked when Assessment.BadgeText.Contains("Linux", StringComparison.OrdinalIgnoreCase) => "BLOCKED · Linux Volume",
            DriveSafetyLevel.Blocked when !string.IsNullOrWhiteSpace(DriveFormat) && !DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && !DriveFormat.Equals("ReFS", StringComparison.OrdinalIgnoreCase) => $"BLOCKED · {DriveFormat}",
            _ => "BLOCKED · Unsafe Drive"
        };

    public string SummaryReason => _isTurkish
        ? Assessment.SummaryReason
        : SafetyLevel switch
        {
            DriveSafetyLevel.SafeRecommended => "Safe Windows system drive (NTFS). Fully compatible with all installer types.",
            DriveSafetyLevel.SecondaryAllowed => "Secondary local NTFS data drive. Some Windows installers may still default to C:\\.",
            DriveSafetyLevel.Caution when Assessment.IsOnlyLowOnSpace => $"Only {FreeGb:F1} GB free; at least {DriveSafetyAssessment.RecommendedFreeGb:F0} GB is recommended.",
            DriveSafetyLevel.Caution => $"Non-system or special volume ({FreeGb:F1} / {TotalGb:F1} GB). Verify before approving.",
            _ => $"Drive '{DriveRoot}' ({DriveFormat}) is blocked as an unsafe installation target."
        };

    public string FindingsText => _isTurkish
        ? string.Join("\n• ", Assessment.RiskFindings)
        : SummaryReason;

    public string DisplayLabel => string.IsNullOrWhiteSpace(VolumeLabel)
        ? $"{DriveRoot}  ·  {FreeGb:F1} / {TotalGb:F1} GB ({DriveFormat})  —  {BadgeText}"
        : $"{DriveRoot} ({VolumeLabel})  ·  {FreeGb:F1} / {TotalGb:F1} GB ({DriveFormat})  —  {BadgeText}";

    public void SetCulture(bool isTurkish)
    {
        if (_isTurkish == isTurkish) return;
        _isTurkish = isTurkish;
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(SummaryReason));
        OnPropertyChanged(nameof(FindingsText));
        OnPropertyChanged(nameof(DisplayLabel));
    }

    public DriveOptionViewModel(DriveSafetyAssessment assessment)
    {
        Assessment = assessment ?? throw new ArgumentNullException(nameof(assessment));
    }
}

public sealed record UiLogRow(
    string Timestamp,
    string Severity,
    string Operation,
    string PackageId,
    string Message);

/// <summary>One app on the setup screen, from "will be installed" to its result.</summary>
public sealed class SetupRowViewModel(PackageItemViewModel app) : ObservableObject
{
    private string _statusText = string.Empty;
    private string _advice = string.Empty;
    private string _technicalDetail = string.Empty;

    public PackageItemViewModel App { get; } = app;

    public Application.Setup.SetupRowState State { get; private set; }

    /// <summary>False for an app that another one on the list needs. <see cref="Show"/> announces the change.</summary>
    public bool CanRemove { get; set; }

    public InstallOutcome? Outcome { get; private set; }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    public string Advice { get => _advice; private set => SetProperty(ref _advice, value); }

    public string TechnicalDetail { get => _technicalDetail; private set => SetProperty(ref _technicalDetail, value); }

    public bool HasAdvice => Advice.Length > 0;

    public bool IsWorking => State is Application.Setup.SetupRowState.Preparing or Application.Setup.SetupRowState.Installing;

    public bool IsGood => State is Application.Setup.SetupRowState.Installed or Application.Setup.SetupRowState.AlreadyInstalled;

    public bool IsProblem => State is Application.Setup.SetupRowState.Failed or Application.Setup.SetupRowState.Blocked or Application.Setup.SetupRowState.Interrupted;

    /// <summary>Read by screen readers as one sentence.</summary>
    public string AccessibleName => $"{App.DisplayName}, {StatusText}. {Advice}";

    public void Show(Application.Setup.SetupRowState state, string statusText, InstallOutcome? outcome = null, string advice = "", string technicalDetail = "")
    {
        State = state;
        Outcome = outcome;
        StatusText = statusText;
        Advice = advice;
        TechnicalDetail = technicalDetail;
        OnPropertyChanged(string.Empty);
    }
}
