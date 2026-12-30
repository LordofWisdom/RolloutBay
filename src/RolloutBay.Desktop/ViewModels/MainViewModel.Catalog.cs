using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using RolloutBay.Application.Catalog;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Deployment;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public string SearchQuery
    {
        get => _searchQuery;
        set { if (SetProperty(ref _searchQuery, value)) ApplyCatalogFilter(); }
    }

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            var safe = string.IsNullOrWhiteSpace(value) ? AllCategoryValue : value;
            if (SetProperty(ref _selectedCategory, safe)) ApplyCatalogFilter();
        }
    }

    public LocalizedEnumOption<CatalogStatusFilter> SelectedCatalogStatusFilterOption
    {
        get => _selectedCatalogStatusFilterOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedCatalogStatusFilterOption, value))
            {
                ApplyCatalogFilter();
            }
        }
    }

    public string FolderImportSourcePath
    {
        get => _folderImportSourcePath;
        set { if (SetProperty(ref _folderImportSourcePath, value)) ScanLocalFolderCommand.RaiseCanExecuteChanged(); }
    }

    public bool FolderImportIncludeSubfolders
    {
        get => _folderImportIncludeSubfolders;
        set => SetProperty(ref _folderImportIncludeSubfolders, value);
    }

    public string FolderImportCopyTargetPath
    {
        get => _folderImportCopyTargetPath;
        set => SetProperty(ref _folderImportCopyTargetPath, value);
    }

    public string FolderImportStatusMessage
    {
        get => _folderImportStatusMessage;
        private set => SetProperty(ref _folderImportStatusMessage, value);
    }

    public string NasUncPath { get => _nasUncPath; set => SetProperty(ref _nasUncPath, value); }
    public string NasUsername { get => _nasUsername; set => SetProperty(ref _nasUsername, value); }
    public string NasStatusMessage { get => _nasStatusMessage; private set => SetProperty(ref _nasStatusMessage, value); }

    public int SelectedPackageCount => AllPackages.Count(p => p.IsSelected);
    public bool HasSelectedPackages => SelectedPackageCount > 0;
    public int TotalPackageCount => AllPackages.Count;
    public int InstalledPackageCount => AllPackages.Count(p => p.IsDetectedInstalled);
    public bool IsCatalogEmpty => AllPackages.Count == 0;
    public bool HasCatalogPackages => AllPackages.Count > 0;
    public int LocalReadyCount => AllPackages.Count(p => p.IsLocalSourcePresent);

    public PackageItemViewModel? SelectedPackageForEdit
    {
        get => _selectedPackageForEdit;
        set
        {
            if (SetProperty(ref _selectedPackageForEdit, value))
            {
                LoadPackageIntoEditor(value);
                OnPropertyChanged(nameof(HasSelectedPackageForEdit));
                RemovePackageCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedPackageForEdit => SelectedPackageForEdit is not null;

    public string EditPkgId { get => _editPkgId; set => SetProperty(ref _editPkgId, value); }
    public string EditPkgName
    {
        get => _editPkgName;
        set { if (SetProperty(ref _editPkgName, value)) SavePackageCommand.RaiseCanExecuteChanged(); }
    }
    public string EditPkgVendor { get => _editPkgVendor; set => SetProperty(ref _editPkgVendor, value); }
    public string EditPkgVersion { get => _editPkgVersion; set => SetProperty(ref _editPkgVersion, value); }
    public string EditPkgCategory { get => _editPkgCategory; set => SetProperty(ref _editPkgCategory, value); }
    public string EditPkgRelativePath { get => _editPkgRelativePath; set => SetProperty(ref _editPkgRelativePath, value); }
    public string EditPkgCustomSourceDir { get => _editPkgCustomSourceDir; set => SetProperty(ref _editPkgCustomSourceDir, value); }
    public string EditPkgPublisher { get => _editPkgPublisher; set => SetProperty(ref _editPkgPublisher, value); }
    public string EditPkgOfficialUrl { get => _editPkgOfficialUrl; set => SetProperty(ref _editPkgOfficialUrl, value); }
    public string EditPkgWingetId { get => _editPkgWingetId; set => SetProperty(ref _editPkgWingetId, value); }
    public string EditPkgSha256 { get => _editPkgSha256; set => SetProperty(ref _editPkgSha256, value); }
    public string EditPkgSilentArgs { get => _editPkgSilentArgs; set => SetProperty(ref _editPkgSilentArgs, value); }
    public bool EditPkgAllowOnlineUpdate { get => _editPkgAllowOnlineUpdate; set => SetProperty(ref _editPkgAllowOnlineUpdate, value); }

    private void SelectAllVisible() { foreach (var item in FilteredPackages) item.IsSelected = true; }
    private void ClearSelection() { foreach (var item in AllPackages) item.IsSelected = false; }

    private void RebuildCatalogCategories()
    {
        var desired = AllPackages
            .Select(p => p.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, TurkishComparer)
            .Prepend(AllCategoryValue)
            .ToList();

        SyncCategoryCollection(Categories, desired);
        if (!Categories.Contains(_selectedCategory)) SelectedCategory = AllCategoryValue;
    }

    private void ApplyCatalogFilter()
    {
        FilteredPackages.Clear();
        var query = SearchQuery.Trim();
        var activeCategory = string.IsNullOrWhiteSpace(SelectedCategory) ? AllCategoryValue : SelectedCategory;
        var statusFilter = _selectedCatalogStatusFilterOption?.Value ?? CatalogStatusFilter.All;

        foreach (var item in AllPackages)
        {
            var statusMatch = statusFilter switch
            {
                CatalogStatusFilter.Selected => item.IsSelected,
                CatalogStatusFilter.Installed => item.IsDetectedInstalled,
                CatalogStatusFilter.NotInstalled => !item.IsDetectedInstalled,
                CatalogStatusFilter.HasUpdate => item.HasUpdateAvailable,
                _ => true
            };

            if (!statusMatch) continue;

            var categoryMatch = string.Equals(activeCategory, AllCategoryValue, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Category, activeCategory, StringComparison.OrdinalIgnoreCase);

            var queryMatch = string.IsNullOrWhiteSpace(query)
                || SearchText.Matches(item.DisplayName, query)
                || SearchText.Matches(item.Vendor, query)
                || SearchText.Matches(item.Id, query);

            if (categoryMatch && queryMatch) FilteredPackages.Add(item);
        }
    }

    private void AddPackageViewModel(PackageDefinition pkg)
    {
        var vm = new PackageItemViewModel(pkg);
        vm.SetCulture(IsTurkish);
        var matchedOnline = _allOnlineCatalogRows.FirstOrDefault(r =>
            (!string.IsNullOrWhiteSpace(pkg.Source.WingetId) && string.Equals(r.WingetId, pkg.Source.WingetId, StringComparison.OrdinalIgnoreCase))
            || string.Equals(r.DisplayName, pkg.DisplayName, StringComparison.OrdinalIgnoreCase));
        if (matchedOnline is not null)
        {
            vm.BrandBrush = matchedOnline.BrandBrush;
            vm.SummaryText = matchedOnline.Summary;
            if (matchedOnline.HasAppIcon) vm.AppIcon = matchedOnline.AppIcon;
        }

        vm.PropertyChanged += (_, args) =>
        {
            if (string.Equals(args.PropertyName, nameof(PackageItemViewModel.IsSelected), StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(SelectedPackageCount));
                OnPropertyChanged(nameof(HasSelectedPackages));
                OnPropertyChanged(nameof(InstallSelectedLabel));
                if (SelectedNavIndex == AppPage.Setup && _isSetupChosen && !_isApplyingSelection)
                {
                    EvaluatePreFlightQuietly();
                }
            }
            else if (string.Equals(args.PropertyName, nameof(PackageItemViewModel.IsDetectedInstalled), StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(InstalledPackageCount));
            }
        };
        AllPackages.Add(vm);
        _ = LoadPackageIconAsync(vm, matchedOnline?.Entry.EffectiveIconDomain);
    }

    private async Task LoadPackageIconAsync(PackageItemViewModel vm, string? preferredIconDomain)
    {
        if (vm.HasAppIcon) return;
        var ct = _iconLoadCts.Token;

        var rel = vm.Model.Source.RelativePath;
        if (!string.IsNullOrWhiteSpace(rel) && !Path.IsPathRooted(rel) && !rel.Contains("..", StringComparison.Ordinal))
        {
            var roots = new List<string>();
            if (!string.IsNullOrWhiteSpace(vm.Model.Source.CustomSourceDirectory)) roots.Add(vm.Model.Source.CustomSourceDirectory);
            roots.Add(ResolveDataPath(string.IsNullOrWhiteSpace(SourcePathSetting) ? "installers" : SourcePathSetting));
            foreach (var root in roots)
            {
                try
                {
                    var full = PathGuard.ResolveSafePath(root, rel);
                    if (await Task.Run(() => File.Exists(full), ct).ConfigureAwait(false))
                    {
                        var localIcon = await _iconService.GetIconFromLocalFileAsync(full, ct).ConfigureAwait(false);
                        if (localIcon is not null && !ct.IsCancellationRequested)
                        {
                            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => vm.AppIcon = localIcon);
                            return;
                        }
                    }
                }
                catch (Exception ex) when (ex is PathSecurityException or OperationCanceledException)
                {
                    // Skip unsafe path or shutdown cancel.
                }
            }
        }

        var domain = string.IsNullOrWhiteSpace(preferredIconDomain)
            ? IconDomains.FromDownloadUrl(vm.Model.Source.OfficialDownloadUrl)
            : preferredIconDomain;

        if (!string.IsNullOrWhiteSpace(domain))
        {
            try
            {
                var webIcon = await _iconService.GetIconByDomainAsync(domain, ct).ConfigureAwait(false);
                if (webIcon is not null && !ct.IsCancellationRequested)
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => vm.AppIcon = webIcon);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown.
            }
        }
    }

    /// <summary>Reading many files takes long; meanwhile the idle lock must not empty the catalog that is being filled.</summary>
    private async Task WhileReadingInstallersAsync(Func<Task> work)
    {
        if (TellIfBusy()) return;
        SetReadingInstallers(true);
        try
        {
            await work().ConfigureAwait(true);
        }
        finally
        {
            SetReadingInstallers(false);
        }
    }

    private void SetReadingInstallers(bool value)
    {
        _isReadingInstallers = value;
        if (!value) RecordUserInteractionForAdminSession();
        OnPropertyChanged(nameof(IsBusy));
        RefreshCommandStates();
    }

    // ==================== LOCAL FOLDER BATCH IMPORT ====================

    private void BrowseFolderImportSource()
    {
        var dialog = new OpenFolderDialog
        {
            Title = IsTurkish
                ? "Kurulum dosyalarının bulunduğu klasörü seçin"
                : "Select Folder Containing Installer Files"
        };

        if (dialog.ShowDialog() == true)
        {
            FolderImportSourcePath = dialog.FolderName;
            if (ScanLocalFolderCommand.CanExecute(null))
            {
                ScanLocalFolderCommand.Execute(null);
            }
        }
    }

    private void BrowseFolderCopyTarget()
    {
        var dialog = new OpenFolderDialog
        {
            Title = IsTurkish
                ? "Dosyaların kopyalanacağı klasörü seçin"
                : "Select the folder to copy to"
        };

        if (dialog.ShowDialog() == true)
        {
            FolderImportCopyTargetPath = dialog.FolderName;
        }
    }

    private Task ScanLocalFolderAsync() => WhileReadingInstallersAsync(ScanLocalFolderCoreAsync);

    private async Task ScanLocalFolderCoreAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Klasörden Yazılım Tarama")) return;
        var folder = FolderImportSourcePath.Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            FolderImportStatusMessage = IsTurkish ? "Geçerli ve erişilebilir bir klasör seçin." : "Select a valid and accessible folder.";
            return;
        }

        FolderImportStatusMessage = IsTurkish
            ? "Dosyalar okunuyor…"
            : "Reading the files…";
        var discovered = await LocalFolderImportService
            .ScanFolderAsync(folder, FolderImportIncludeSubfolders, computeSha256: true)
            .ConfigureAwait(true);

        FolderDiscoveredItems.Clear();
        foreach (var item in discovered) FolderDiscoveredItems.Add(new FolderDiscoveredItemViewModel(item));

        ImportSelectedFolderPackagesCommand.RaiseCanExecuteChanged();
        FolderImportStatusMessage = discovered.Count > 0
            ? (IsTurkish ? $"{discovered.Count} kurulum dosyası bulundu." : $"{discovered.Count} setup file(s) found.")
            : (IsTurkish ? "Bu konumda desteklenen kurulum dosyası (.exe, .msi, .msix, .msixbundle, .ps1) bulunamadı." : "No supported installers (.exe, .msi, .msix, .ps1) found.");
        AppendUiLog("Bilgi", "KonumTarama", "-", $"{discovered.Count} kurulum dosyası tarandı.");
    }

    private Task ImportSelectedFolderPackagesAsync() => WhileReadingInstallersAsync(ImportSelectedFolderPackagesCoreAsync);

    private async Task ImportSelectedFolderPackagesCoreAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Klasörden İçe Aktarma")) return;
        var chosen = FolderDiscoveredItems.Where(i => i.IsSelected).ToList();
        if (chosen.Count == 0)
        {
            ShowToast(IsTurkish ? "Seçim Gerekli" : "Selection Required", IsTurkish ? "Kataloğa eklenecek en az bir kurulum dosyası seçin." : "Select at least one installer to import.", isError: true);
            return;
        }

        var importMode = SelectedFolderImportModeOption.Value;
        var copyTarget = string.IsNullOrWhiteSpace(FolderImportCopyTargetPath)
            ? ResolveDataPath(SourcePathSetting)
            : FolderImportCopyTargetPath.Trim();

        var msg = await ImportInstallersAsync(chosen, importMode, copyTarget, PackageOrigin.ManualLocal).ConfigureAwait(true);
        FolderImportStatusMessage = msg;
        StatusBannerText = msg;
        ShowToast(L["Nas.AddedTitle"], msg, isError: false, CatalogTabMine, () => { SelectedNavIndex = AppPage.Software; SelectedCatalogTabIndex = 0; });
        AppendUiLog("Bilgi", "KonumİçeAktarım", "-", msg);
    }

    /// <summary>Adds the chosen files to the catalog, saves it and returns a summary for the user.</summary>
    private async Task<string> ImportInstallersAsync(
        IReadOnlyList<FolderDiscoveredItemViewModel> chosen,
        FolderImportMode importMode,
        string? copyTarget,
        PackageOrigin origin)
    {
        var added = 0;
        var updated = 0;
        var failed = new List<string>();

        foreach (var item in chosen)
        {
            try
            {
                // The file is read completely for its hash, which can take a while on a network share.
                var pkg = await Task.Run(() => LocalFolderImportService.BuildPackageAsync(
                    item.Model, item.DisplayName, item.Vendor, item.Version, item.Category, item.SilentArgs,
                    importMode, copyTarget, origin)).ConfigureAwait(true);

                var existing = AllPackages.FirstOrDefault(p => string.Equals(p.Id, pkg.Id, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    existing.Model = pkg;
                    existing.UpdateStatusText = "Kapalı (Manuel)";
                    updated++;
                }
                else
                {
                    AddPackageViewModel(pkg);
                    added++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathSecurityException or InvalidOperationException)
            {
                failed.Add(item.FileName);
                AppendUiLog("Hata", "KonumİçeAktarım", item.FileName, ex.Message);
            }
        }

        await PersistCatalogAsync().ConfigureAwait(true);
        await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
        RefreshSetEditor();

        var message = string.Format(CultureInfo.CurrentCulture, L["Import.Done"], added, updated);
        return failed.Count == 0
            ? message
            : message + " " + string.Format(CultureInfo.CurrentCulture, L["Import.Failed"], string.Join(", ", failed));
    }

    // ==================== NAS CONNECTION & SCAN ====================

    public Task TestAndScanNasAsync(string? transientPassword) => WhileReadingInstallersAsync(() => TestAndScanNasCoreAsync(transientPassword));

    private async Task TestAndScanNasCoreAsync(string? transientPassword)
    {
        if (!EnsureAdminUnlockedForMutation("NAS/SMB Bağlantısı")) return;
        NasStatusMessage = L["Nas.Connecting"];
        var path = NasUncPath.Trim();
        var user = NasUsername.Trim();
        var turkish = IsTurkish;

        var result = await Task.Run(() => NasConnectionService.TestAndConnect(path, user, transientPassword, turkish)).ConfigureAwait(true);
        if (!result.Connected)
        {
            NasDiscoveredItems.Clear();
            ImportNasPackagesCommand.RaiseCanExecuteChanged();
            NasStatusMessage = result.Message;
            ShowToast(L["Nas.FailedTitle"], result.Message, isError: true);
            AppendUiLog("Uyarı", "NasBağlantı", "-", result.Message);
            return;
        }

        NasStatusMessage = L["Nas.Reading"];
        // Hashes are computed for the chosen files only; reading every file over the network would take too long.
        var discovered = await Task.Run(() => LocalFolderImportService.ScanFolderAsync(path, computeSha256: false)).ConfigureAwait(true);
        NasDiscoveredItems.Clear();
        foreach (var item in discovered) NasDiscoveredItems.Add(new FolderDiscoveredItemViewModel(item));

        SourcePathSetting = path;
        await ScanLocalSourcesAsync().ConfigureAwait(true);
        ImportNasPackagesCommand.RaiseCanExecuteChanged();
        NasStatusMessage = string.Format(CultureInfo.CurrentCulture, L[discovered.Count < LocalFolderImportService.MaxFiles ? "Nas.Found" : "Nas.FoundLimit"], discovered.Count);
        ShowToast(L["Nas.ConnectedTitle"], NasStatusMessage, isError: false);
        AppendUiLog("Bilgi", "NasBağlantı", "-", $"NAS tarandı: {discovered.Count} kurulum dosyası bulundu ({result.LatencyMs} ms).");
    }

    private Task ImportSelectedNasPackagesAsync() => WhileReadingInstallersAsync(ImportSelectedNasPackagesCoreAsync);

    private async Task ImportSelectedNasPackagesCoreAsync()
    {
        if (!EnsureAdminUnlockedForMutation("NAS İçe Aktarma")) return;
        var chosen = NasDiscoveredItems.Where(i => i.IsSelected).ToList();
        if (chosen.Count == 0)
        {
            ShowToast(IsTurkish ? "Seçim Gerekli" : "Selection Required", IsTurkish ? "İçe aktarılacak kurulum dosyası seçilmedi." : "No installers selected for import.", isError: true);
            return;
        }

        NasStatusMessage = L["Nas.Importing"];
        var msg = await ImportInstallersAsync(chosen, FolderImportMode.UseExistingLocation, null, PackageOrigin.NasImported).ConfigureAwait(true);
        NasStatusMessage = msg;
        StatusBannerText = msg;
        ShowToast(L["Nas.AddedTitle"], msg, isError: false, CatalogTabMine, () => { SelectedNavIndex = AppPage.Software; SelectedCatalogTabIndex = 0; });
        AppendUiLog("Bilgi", "NasİçeAktarım", "-", msg);
    }

    // ==================== MANUAL PACKAGE & REMOVAL ====================

    private async Task BrowseLocalInstallerAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Yerel Kurulum Dosyası Seçme")) return;
        var dialog = new OpenFileDialog
        {
            Title = IsTurkish ? "Manuel Kurulum Dosyası Seçin" : "Select Local Installer File",
            Filter = (IsTurkish ? "Kurulum Dosyaları" : "Installer files") + " (*.exe;*.msi;*.msix;*.msixbundle;*.ps1)|*.exe;*.msi;*.msix;*.msixbundle;*.ps1|" + (IsTurkish ? "Tüm Dosyalar" : "All files") + " (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        var selectedFile = dialog.FileName;
        var verifier = new Sha256IntegrityVerifier();
        var hash = await verifier.ComputeSha256Async(selectedFile).ConfigureAwait(true);

        var fileName = Path.GetFileName(selectedFile);
        var (displayName, vendor, version) = LocalFolderImportService.ExtractMetadata(selectedFile, fileName);
        var guessedType = GuessInstallerType(fileName);

        EditPkgId = SanitizeId(displayName);
        EditPkgName = displayName;
        EditPkgVendor = vendor;
        EditPkgVersion = version;
        EditPkgCategory = LocalFolderImportService.GuessCategory(displayName, vendor, fileName);
        EditPkgRelativePath = fileName;
        EditPkgCustomSourceDir = Path.GetDirectoryName(selectedFile) ?? string.Empty;
        EditPkgSilentArgs = LocalFolderImportService.GuessSilentArguments(guessedType, displayName, vendor, fileName);
        EditPkgSha256 = hash;
        EditPkgPublisher = string.Empty;
        EditPkgOfficialUrl = string.Empty;
        EditPkgWingetId = string.Empty;
        _editPkgOrigin = PackageOrigin.ManualLocal;
        EditPkgAllowOnlineUpdate = false;
        EditPkgUpdatePolicy = UpdatePolicy.ManualOnly;

        ShowToast(IsTurkish ? "Dosya Okundu" : "File Inspected", IsTurkish ? $"'{fileName}' ürün bilgileri ve SHA-256 özeti dolduruldu." : $"The details and the SHA-256 hash of '{fileName}' were filled in.", isError: false);
    }

    private void LoadPackageIntoEditor(PackageItemViewModel? item)
    {
        if (item is null) { StartNewManualPackage(); return; }

        EditPkgId = item.Id;
        EditPkgName = item.DisplayName;
        EditPkgVendor = item.Vendor;
        EditPkgVersion = item.Version;
        EditPkgCategory = item.Category;
        EditPkgRelativePath = item.Model.Source.RelativePath;
        EditPkgCustomSourceDir = item.Model.Source.CustomSourceDirectory ?? string.Empty;
        EditPkgPublisher = item.Model.Source.ExpectedPublisher ?? string.Empty;
        EditPkgOfficialUrl = item.Model.Source.OfficialDownloadUrl ?? string.Empty;
        EditPkgWingetId = item.Model.Source.WingetId ?? string.Empty;
        EditPkgSha256 = item.Model.Source.Sha256 ?? string.Empty;
        EditPkgSilentArgs = string.Join(' ', item.Model.SilentArguments);
        EditPkgUpdatePolicy = item.Model.Source.UpdatePolicy;
        _editPkgOrigin = item.Model.Source.Origin;
        EditPkgAllowOnlineUpdate = item.Model.Source.AllowOnlineUpdateCheck;
    }

    private void StartNewManualPackage()
    {
        if (IsAdminLockedMode) return;
        SelectedPackageForEdit = null;
        EditPkgId = $"manual-{DateTimeOffset.Now:HHmmss}";
        EditPkgName = IsTurkish ? "Yeni Manuel Yazılım" : "New Manual Package";
        EditPkgVendor = IsTurkish ? "Kurum İçi / Özel" : "Internal / Custom";
        EditPkgVersion = "1.0";
        EditPkgCategory = IsTurkish ? "Manuel Yazılımlar" : "Manual Packages";
        EditPkgRelativePath = "setup.exe";
        EditPkgCustomSourceDir = string.Empty;
        EditPkgOfficialUrl = string.Empty;
        EditPkgWingetId = string.Empty;
        EditPkgSha256 = string.Empty;
        EditPkgPublisher = string.Empty;
        EditPkgSilentArgs = "/S";
        _editPkgOrigin = PackageOrigin.ManualLocal;
        EditPkgAllowOnlineUpdate = false;
        EditPkgUpdatePolicy = UpdatePolicy.ManualOnly;
        SavePackageCommand.RaiseCanExecuteChanged();
    }

    private async Task SavePackageAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Yazılım Paketi Kaydetme")) return;

        // Validate Official HTTPS URL if supplied
        var trimmedUrl = EditPkgOfficialUrl.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedUrl))
        {
            if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var parsedUrl)
                || !string.Equals(parsedUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || parsedUrl.IsLoopback)
            {
                ShowToast(
                    IsTurkish ? "Geçersiz İndirme Adresi" : "Invalid Download URL",
                    IsTurkish ? "Resmi üretici bağlantısı geçerli bir HTTPS adresi olmalıdır (https://...)." : "Official download URL must be a valid non-loopback HTTPS address.",
                    isError: true);
                return;
            }
        }

        // Validate SHA-256 hex string if supplied
        var trimmedSha = EditPkgSha256.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedSha)
            && (trimmedSha.Length != 64 || !trimmedSha.All(c => Uri.IsHexDigit(c))))
        {
            ShowToast(
                IsTurkish ? "Geçersiz SHA-256 Özeti" : "Invalid SHA-256 Hash",
                IsTurkish ? "SHA-256 değeri tam olarak 64 karakterlik onaltılık (hex) dizge olmalıdır veya boş bırakılmalıdır." : "SHA-256 must be exactly 64 hexadecimal characters or left blank.",
                isError: true);
            return;
        }

        var id = string.IsNullOrWhiteSpace(EditPkgId) ? SanitizeId(EditPkgName) : SanitizeId(EditPkgId);
        var existingVm = AllPackages.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        var baseModel = existingVm?.Model;

        var silentArgs = string.IsNullOrWhiteSpace(EditPkgSilentArgs)
            ? (baseModel?.SilentArguments ?? ["/S"])
            : EditPkgSilentArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var updatedPackage = new PackageDefinition
        {
            Id = id,
            DisplayName = EditPkgName.Trim(),
            Vendor = EditPkgVendor.Trim(),
            Version = string.IsNullOrWhiteSpace(EditPkgVersion) ? "1.0" : EditPkgVersion.Trim(),
            Category = string.IsNullOrWhiteSpace(EditPkgCategory) ? "Genel" : EditPkgCategory.Trim(),
            Architectures = baseModel?.Architectures ?? ["x64"],
            MinOsBuild = baseModel?.MinOsBuild ?? 19041,
            InstallerType = baseModel?.InstallerType ?? GuessInstallerType(EditPkgRelativePath),
            Scope = baseModel?.Scope ?? InstallScope.PerMachine,
            RequiresElevation = baseModel?.RequiresElevation ?? true,
            SilentArguments = silentArgs,
            Prerequisites = baseModel?.Prerequisites ?? [],
            TimeoutSeconds = baseModel?.TimeoutSeconds ?? 600,
            SuccessExitCodes = baseModel?.SuccessExitCodes ?? [0],
            RebootRequiredExitCodes = baseModel?.RebootRequiredExitCodes ?? [3010],
            // With another WinGet ID it is another app; the old rule would report that one as installed.
            Detection = (string.Equals(baseModel?.Source.WingetId ?? string.Empty, EditPkgWingetId.Trim(), StringComparison.OrdinalIgnoreCase)
                ? baseModel?.Detection
                : null) ?? new DetectionRule
            {
                Type = DetectionType.RegistryUninstall,
                Target = InstalledSoftwareDetector.NormalizeDisplayNameForLookup(EditPkgName.Trim()) + "*"
            },
            LicenseNote = baseModel?.LicenseNote ?? string.Empty,
            Source = new PackageSourceEdit(
                EditPkgRelativePath, EditPkgCustomSourceDir, trimmedUrl, EditPkgWingetId, trimmedSha, EditPkgPublisher, EditPkgAllowOnlineUpdate, EditPkgUpdatePolicy)
                .Apply(baseModel?.Source, _editPkgOrigin)
        };

        if (existingVm is not null)
        {
            existingVm.Model = updatedPackage;
            existingVm.UpdateStatusText = updatedPackage.Source.AllowOnlineUpdateCheck ? "Denetlenmedi" : "Kapalı (Manuel)";
        }
        else
        {
            AddPackageViewModel(updatedPackage);
        }

        await PersistCatalogAsync().ConfigureAwait(true);
        await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
        RefreshSetEditor();
        var msg = IsTurkish ? $"'{updatedPackage.DisplayName}' kaydedildi." : $"Saved '{updatedPackage.DisplayName}'.";
        StatusBannerText = msg;
        ShowToast(IsTurkish ? "Yazılım Kaydedildi" : "Package Saved", msg, isError: false, CatalogTabMine, () => { SelectedNavIndex = AppPage.Software; SelectedCatalogTabIndex = 0; });
        AppendUiLog("Bilgi", "PaketKaydet", updatedPackage.Id, msg);
    }

    private async Task RemoveSelectedPackageAsync()
    {
        if (SelectedPackageForEdit is null) return;
        await RemovePackageCoreAsync(SelectedPackageForEdit, askConfirmation: true).ConfigureAwait(true);
        SelectedCatalogTabIndex = 0;
    }

    private async Task RemovePackageDirectAsync(PackageItemViewModel? pkg)
    {
        if (pkg is null) return;
        await RemovePackageCoreAsync(pkg, askConfirmation: true).ConfigureAwait(true);
    }

    private async Task RemovePackageCoreAsync(PackageItemViewModel removed, bool askConfirmation)
    {
        if (!EnsureAdminUnlockedForMutation("Katalogdan Yazılım Çıkarma")) return;
        if (askConfirmation)
        {
            var confirm = MessageBox.Show(
                IsTurkish
                    ? $"'{removed.DisplayName}' yazılımı katalogdan çıkarılsın mı?\n\n(Bu işlem bilgisayarda kurulu programı silmez; yalnızca RolloutBay katalog listesinden çıkarır.)"
                    : $"Remove '{removed.DisplayName}' from your RolloutBay catalog?\n\n(This does not uninstall it from Windows; it only removes it from the catalog list.)",
                IsTurkish ? "Katalogdan Çıkar" : "Remove From Catalog",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }
        }

        AllPackages.Remove(removed);
        if (SelectedPackageForEdit == removed)
        {
            SelectedPackageForEdit = AllPackages.FirstOrDefault();
        }

        var profilesChanged = false;
        foreach (var profile in AllProfiles)
        {
            if (profile.Model.PackageIds.Any(id => string.Equals(id, removed.Id, StringComparison.OrdinalIgnoreCase)))
            {
                profile.Model = profile.Model with
                {
                    PackageIds = profile.Model.PackageIds.Where(id => !string.Equals(id, removed.Id, StringComparison.OrdinalIgnoreCase)).ToList()
                };
                profilesChanged = true;
            }
        }

        if (profilesChanged)
        {
            await PersistAllProtectedOrPlaintextAsync(saveCatalog: false, saveProfiles: true, saveSettings: false).ConfigureAwait(true);
        }

        await PersistCatalogAsync().ConfigureAwait(true);
        RefreshSetEditor();
        OnPropertyChanged(nameof(SelectedPackageCount));
        OnPropertyChanged(nameof(HasSelectedPackages));
        if (HasPreFlightRun) EvaluatePreFlightQuietly();

        ShowToast(
            IsTurkish ? "Katalogdan Çıkarıldı" : "Removed From Catalog",
            IsTurkish ? $"'{removed.DisplayName}' katalogdan çıkarıldı." : $"'{removed.DisplayName}' removed from catalog.",
            isError: false);
        AppendUiLog("Bilgi", "KatalogÇıkar", removed.Id, $"Katalogdan çıkarıldı: {removed.DisplayName}.");
    }

    private async Task PersistCatalogAsync()
    {
        _catalog = new SoftwareCatalog
        {
            SchemaVersion = _catalog.SchemaVersion,
            Packages = AllPackages.Select(p => p.Model).ToList()
        };

        await PersistAllProtectedOrPlaintextAsync(saveCatalog: true, saveProfiles: false, saveSettings: false).ConfigureAwait(true);

        RebuildCatalogCategories();
        RefreshProfileSummaries();
        ApplyCatalogFilter();
        await ScanLocalSourcesAsync().ConfigureAwait(true);
        RefreshOnlineCatalogMembership();
        OnPropertyChanged(nameof(TotalPackageCount));
        OnPropertyChanged(nameof(IsCatalogEmpty));
        OnPropertyChanged(nameof(HasCatalogPackages));
    }

    /// <summary>
    /// Non-blocking local &amp; NAS file presence check (prevents UI hangs on offline SMB/UNC shares).
    /// </summary>
    private async Task ScanLocalSourcesAsync()
    {
        var defaultSourceDir = ResolveDataPath(string.IsNullOrWhiteSpace(SourcePathSetting) ? "installers" : SourcePathSetting);
        var cacheDir = ResolveDataPath(string.IsNullOrWhiteSpace(CachePathSetting) ? "installers" : CachePathSetting);
        var snapshot = AllPackages.Select(p => (Item: p, p.Model)).ToList();
        var catalogPackages = snapshot.Select(entry => entry.Model).ToList();

        var presenceMap = await Task.Run(() =>
        {
            var results = new Dictionary<PackageItemViewModel, bool>(snapshot.Count);
            foreach (var entry in snapshot)
            {
                var present = false;
                foreach (var location in InstallerSourceLayout.GetOfflineCandidates(entry.Model, [defaultSourceDir], cacheDir, catalogPackages))
                {
                    try
                    {
                        if (File.Exists(PathGuard.ResolveSafePath(location.Root, location.RelativePath)))
                        {
                            present = true;
                            break;
                        }
                    }
                    catch (PathSecurityException)
                    {
                        // Ignore unsafe path cleanly.
                    }
                }

                results[entry.Item] = present;
            }

            return results;
        }).ConfigureAwait(true);

        foreach (var kv in presenceMap)
        {
            kv.Key.IsLocalSourcePresent = kv.Value;
        }

        OnPropertyChanged(nameof(LocalReadyCount));
        StatusBannerText = IsTurkish
            ? $"Hazır dosya: {LocalReadyCount} / {TotalPackageCount}"
            : $"Local ready: {LocalReadyCount} / {TotalPackageCount}";
    }

    // ==================== OFFICIAL UPDATE CHECK & LIVE PROGRESS DOWNLOAD ====================

    private async Task CheckOfficialUpdatesAsync()
    {
        StatusBannerText = IsTurkish ? "Resmi güncelleme takibi açık yazılımlar denetleniyor..." : "Checking tracked packages for updates...";
        using var downloader = new SecureHttpDownloader();
        using var checker = new UpdateCheckService(downloader);

        var updatesFound = 0;
        var skippedManual = 0;
        var catalogDirty = false;

        foreach (var item in AllPackages)
        {
            if (!item.Model.Source.AllowOnlineUpdateCheck)
            {
                item.HasUpdateAvailable = false;
                item.UpdateStatusText = "Kapalı (Manuel)";
                skippedManual++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.Model.Source.OfficialDownloadUrl))
            {
                item.HasUpdateAvailable = false;
                item.UpdateStatusText = "Resmi URL Yok";
                continue;
            }

            var result = await checker.CheckForUpdateAsync(item.Model).ConfigureAwait(true);
            item.HasUpdateAvailable = result.UpdateAvailable;
            item.UpdateStatusText = result.UpdateAvailable
                ? "Yeni Sürüm Hazır"
                : result.Checked ? "Güncel" : "Erişilemedi";

            if (result.UpdateAvailable)
            {
                updatesFound++;
                AppendUiLog("Uyarı", "Güncelleme", item.Id, $"'{item.DisplayName}' için resmi kaynakta yeni sürüm tespit edildi.");

                var effectivePolicy = item.Model.Source.UpdatePolicy == UpdatePolicy.AskBeforeDownload
                    ? DefaultUpdatePolicy
                    : item.Model.Source.UpdatePolicy;

                if (effectivePolicy == UpdatePolicy.AutoDownload)
                {
                    if (await DownloadSinglePackageAsync(item, downloader, result.RemoteETag).ConfigureAwait(true))
                    {
                        catalogDirty = true;
                    }
                }
            }
        }

        if (catalogDirty) await PersistCatalogAsync().ConfigureAwait(true);

        HasPendingUpdates = AllPackages.Any(p => p.HasUpdateAvailable);
        UpdateBannerText = (HasPendingUpdates, IsTurkish) switch
        {
            (true, true) => $"{updatesFound} resmi yazılım için yeni sürüm bulundu ({skippedManual} manuel yazılım korundu).",
            (false, true) => $"Tüm takipli yazılımlar güncel ({skippedManual} manuel yazılım korundu).",
            (true, false) => $"New versions were found for {updatesFound} apps ({skippedManual} manually added apps were left alone).",
            (false, false) => $"All checked apps are up to date ({skippedManual} manually added apps were left alone)."
        };
        StatusBannerText = UpdateBannerText;
        ShowToast(IsTurkish ? "Güncelleme Denetimi" : "Update Check", UpdateBannerText, isError: false);
        await ScanLocalSourcesAsync().ConfigureAwait(true);
    }

    private async Task DownloadSinglePackageFromUiAsync(PackageItemViewModel? item)
    {
        if (item is null || IsBusy) return;

        if (!item.Model.Source.AllowOnlineUpdateCheck || string.IsNullOrWhiteSpace(item.Model.Source.OfficialDownloadUrl))
        {
            ShowToast(IsTurkish ? "İndirilemiyor" : "Cannot Download", $"'{item.DisplayName}' için resmi site bağlantısı veya güncelleme izni kapalı.", isError: true);
            return;
        }

        IsDownloading = true;
        DownloadProgressPercent = 0;
        DownloadStatusText = IsTurkish ? $"İndiriliyor: {item.DisplayName}..." : $"Downloading: {item.DisplayName}...";

        try
        {
            using var downloader = new SecureHttpDownloader();
            using var checker = new UpdateCheckService(downloader);
            var check = await checker.CheckForUpdateAsync(item.Model).ConfigureAwait(true);
            var ok = await DownloadSinglePackageAsync(item, downloader, check.RemoteETag).ConfigureAwait(true);
            if (ok)
            {
                await PersistCatalogAsync().ConfigureAwait(true);
                HasPendingUpdates = AllPackages.Any(p => p.HasUpdateAvailable);
                if (HasPreFlightRun) EvaluatePreFlightQuietly();
                ShowToast(IsTurkish ? "İndirme Tamamlandı" : "Download Complete", $"'{item.DisplayName}' doğrulandı ve kuruluma hazır.", isError: false, NavPreFlight, RunPreFlightCheck);
            }
            else
            {
                ShowToast(IsTurkish ? "İndirme Başarısız" : "Download Failed", $"'{item.DisplayName}' indirilemedi. Ayrıntılar için Log ve Teşhis ekranına bakın.", isError: true);
            }
        }
        finally
        {
            IsDownloading = false;
            DownloadProgressPercent = 0;
            DownloadStatusText = string.Empty;
        }
    }

    private async Task DownloadSelectedOrUpdatedPackagesAsync()
    {
        if (IsBusy) return;

        var targets = AllPackages
            .Where(p => p.Model.Source.AllowOnlineUpdateCheck
                && (p.HasUpdateAvailable || (p.IsSelected && !p.IsLocalSourcePresent))
                && !string.IsNullOrWhiteSpace(p.Model.Source.OfficialDownloadUrl))
            .ToList();

        if (targets.Count == 0)
        {
            ShowToast(IsTurkish ? "İndirilecek Eksik Yok" : "Nothing To Download", IsTurkish ? "Seçili tüm yazılımların kurulum dosyaları zaten hazır." : "All selected installers are already ready.", isError: false);
            return;
        }

        IsDownloading = true;
        DownloadProgressPercent = 0;
        var okCount = 0;

        try
        {
            using var downloader = new SecureHttpDownloader();
            using var checker = new UpdateCheckService(downloader);

            foreach (var item in targets)
            {
                DownloadStatusText = IsTurkish ? $"İndiriliyor: {item.DisplayName}..." : $"Downloading: {item.DisplayName}...";
                var check = await checker.CheckForUpdateAsync(item.Model).ConfigureAwait(true);
                if (await DownloadSinglePackageAsync(item, downloader, check.RemoteETag).ConfigureAwait(true))
                {
                    okCount++;
                }
            }

            if (okCount > 0) await PersistCatalogAsync().ConfigureAwait(true);

            await ScanLocalSourcesAsync().ConfigureAwait(true);
            if (HasPreFlightRun) EvaluatePreFlightQuietly();
            HasPendingUpdates = AllPackages.Any(p => p.HasUpdateAvailable);
            var msg = IsTurkish
                ? $"{okCount} / {targets.Count} resmi yazılım doğrulamalı olarak indirildi."
                : $"{okCount} of {targets.Count} apps were downloaded and verified.";
            StatusBannerText = msg;
            ShowToast(IsTurkish ? "İndirme Tamamlandı" : "Downloads Complete", msg, isError: okCount == 0);
        }
        finally
        {
            IsDownloading = false;
            DownloadProgressPercent = 0;
            DownloadStatusText = string.Empty;
        }
    }

    private async Task<bool> DownloadSinglePackageAsync(
        PackageItemViewModel item,
        SecureHttpDownloader downloader,
        string? remoteETag = null)
    {
        var model = InChosenLanguage([item.Model])[0];
        if (string.IsNullOrWhiteSpace(model.Source.OfficialDownloadUrl)
            || !Uri.TryCreate(model.Source.OfficialDownloadUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var cacheDir = ResolveWritableFolder(string.IsNullOrWhiteSpace(CachePathSetting) ? SourcePathSetting : CachePathSetting);
        var packageCacheDir = InstallerSourceLayout.GetPackageCacheDirectory(cacheDir, item.Id);
        var relPath = string.IsNullOrWhiteSpace(model.Source.RelativePath) ? $"{item.Id}.bin" : model.Source.RelativePath;

        string targetPath;
        try
        {
            targetPath = PathGuard.ResolveSafePath(packageCacheDir, relPath);
        }
        catch (PathSecurityException ex)
        {
            AppendUiLog("Hata", "İndirmeGüvenlik", item.Id, ex.Message);
            return false;
        }

        var progress = new Progress<double>(ratio =>
        {
            DownloadProgressPercent = Math.Clamp(ratio * 100.0, 0, 100);
            DownloadStatusText = IsTurkish ? $"İndiriliyor: {item.DisplayName} (%{DownloadProgressPercent:F0})" : $"Downloading: {item.DisplayName} ({DownloadProgressPercent:F0}%)";
        });

        var expectedSha = item.HasUpdateAvailable ? null : model.Source.Sha256;
        // The hash recorded below pins this file as approved, so a file without a known hash must prove its origin first.
        var result = await ApprovedInstallerDownload.DownloadAsync(
            downloader,
            new AuthenticodeVerifier(),
            uri,
            targetPath,
            expectedSha,
            model.Source.ExpectedPublisher,
            requireSignature: string.IsNullOrWhiteSpace(expectedSha) && RequireAuthenticodeSetting,
            progress).ConfigureAwait(true);
        if (result.Succeeded)
        {
            var updatedSource = new PackageSource
            {
                RelativePath = relPath,
                CustomSourceDirectory = packageCacheDir,
                OfficialDownloadUrl = model.Source.OfficialDownloadUrl,
                WingetId = model.Source.WingetId,
                WingetScopeUndeclared = model.Source.WingetScopeUndeclared,
                Sha256 = result.Sha256Hex ?? model.Source.Sha256,
                ExpectedPublisher = model.Source.ExpectedPublisher,
                OfflineSupported = true,
                OnlineSupported = model.Source.OnlineSupported,
                Origin = model.Source.Origin,
                AllowOnlineUpdateCheck = model.Source.AllowOnlineUpdateCheck,
                UpdatePolicy = model.Source.UpdatePolicy,
                LastKnownETag = remoteETag ?? model.Source.LastKnownETag,
                LastCheckedUtc = DateTimeOffset.UtcNow
            };

            item.Model = model.With(source: updatedSource);
            item.HasUpdateAvailable = false;
            item.IsLocalSourcePresent = true;
            item.UpdateStatusText = "İndirildi (Güncel)";

            var mb = result.BytesDownloaded / (1024.0 * 1024.0);
            var localizedMsg = IsTurkish
                ? $"{mb:F1} MB başarıyla indirildi ({uri.Host})."
                : $"Downloaded {mb:F1} MB successfully from {uri.Host}.";
            AppendUiLog("Bilgi", "İndirme", item.Id, localizedMsg);
            return true;
        }

        AppendUiLog("Hata", "İndirme", item.Id, LocalizeErrorText(result.Message));
        return false;
    }
}
