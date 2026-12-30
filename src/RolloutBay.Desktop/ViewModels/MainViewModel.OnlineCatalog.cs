using System.Diagnostics;
using System.IO;
using RolloutBay.Application.Localization;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public string OnlineSearchQuery
    {
        get => _onlineSearchQuery;
        set
        {
            if (SetProperty(ref _onlineSearchQuery, value))
            {
                ApplyOnlineCatalogFilter();
            }
        }
    }

    public string SelectedOnlineCategory
    {
        get => _selectedOnlineCategory;
        set
        {
            var safe = string.IsNullOrWhiteSpace(value) ? AllOnlineCategoriesValue : value;
            if (SetProperty(ref _selectedOnlineCategory, safe))
            {
                ApplyOnlineCatalogFilter();
            }
        }
    }

    public string SelectedOnlinePricingFilter
    {
        get => _selectedOnlinePricingFilter;
        set
        {
            var safe = string.IsNullOrWhiteSpace(value) ? AllOnlinePricingValue : value;
            if (SetProperty(ref _selectedOnlinePricingFilter, safe))
            {
                ApplyOnlineCatalogFilter();
            }
        }
    }

    public bool IsLiveWinGetSearchActive
    {
        get => _isLiveWinGetSearchActive;
        private set => SetProperty(ref _isLiveWinGetSearchActive, value);
    }

    public OnlineCatalogRowViewModel? SelectedOnlineEntry
    {
        get => _selectedOnlineEntry;
        set
        {
            if (SetProperty(ref _selectedOnlineEntry, value))
            {
                OnPropertyChanged(nameof(HasSelectedOnlineEntry));
                OpenSelectedEntryHomepageCommand.RaiseCanExecuteChanged();
                if (value is not null && IsLiveWinGetSearchActive && !value.HasHomepage)
                {
                    _ = EnrichOnlineEntryWithLiveWinGetDetailsAsync(value);
                }
            }
        }
    }

    public bool HasSelectedOnlineEntry => SelectedOnlineEntry is not null;

    public bool IsOnlineDetailPanelOpen
    {
        get => _isOnlineDetailPanelOpen;
        set
        {
            if (SetProperty(ref _isOnlineDetailPanelOpen, value))
            {
                OnPropertyChanged(nameof(ToggleDetailPanelButtonLabel));
            }
        }
    }

    public string ToggleDetailPanelButtonLabel => IsOnlineDetailPanelOpen
        ? (IsTurkish ? "Detayı Gizle" : "Hide Details")
        : (IsTurkish ? "Detayı Göster" : "Show Details");

    public string OnlineCatalogCountText => IsTurkish
        ? $"{OnlineCatalogItems.Count} / {_allOnlineCatalogRows.Count} yazılım"
        : $"{OnlineCatalogItems.Count} / {_allOnlineCatalogRows.Count} apps";

    public string OnlineStatusMessage
    {
        get => _onlineStatusMessage;
        private set => SetProperty(ref _onlineStatusMessage, value);
    }

    private void LoadCuratedOnlineCatalog()
    {
        _allOnlineCatalogRows.Clear();
        var onlineCatalogFile = _folders.OnlineCatalogFile;
        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(onlineCatalogFile);
        foreach (var entry in entries)
        {
            var row = new OnlineCatalogRowViewModel(entry, IsOnlineEntryInCatalog(entry));
            row.SetCulture(IsTurkish);
            _allOnlineCatalogRows.Add(row);
        }

        IsLiveWinGetSearchActive = false;
        RebuildOnlineCatalogCategories();
        ApplyOnlineCatalogFilter();
        _ = PreloadOnlineCatalogIconsAsync(_allOnlineCatalogRows.ToList());

        var catCount = Math.Max(0, OnlineCatalogCategories.Count - 1);
        OnlineStatusMessage = IsTurkish
            ? $"{_allOnlineCatalogRows.Count} doğrulanmış kurumsal yazılım ({catCount} kategori). İstediğiniz programı tek tıkla kataloğunuza ekleyin veya Canlı WinGet Ara'yı kullanın."
            : $"{_allOnlineCatalogRows.Count} verified enterprise apps ({catCount} categories). Add apps in one click or run Live WinGet Search.";
    }

    private void RebuildOnlineCatalogCategories()
    {
        var desired = _allOnlineCatalogRows
            .Select(r => r.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, TurkishComparer)
            .Prepend(AllOnlineCategoriesValue)
            .ToList();

        SyncCategoryCollection(OnlineCatalogCategories, desired);
        if (!OnlineCatalogCategories.Contains(_selectedOnlineCategory))
        {
            _selectedOnlineCategory = AllOnlineCategoriesValue;
            OnPropertyChanged(nameof(SelectedOnlineCategory));
        }
    }

    private void ApplyOnlineCatalogFilter()
    {
        OnlineCatalogItems.Clear();
        var query = OnlineSearchQuery.Trim();
        var categoryFilter = string.IsNullOrWhiteSpace(SelectedOnlineCategory) ? AllOnlineCategoriesValue : SelectedOnlineCategory;
        var pricingFilter = string.IsNullOrWhiteSpace(SelectedOnlinePricingFilter) ? AllOnlinePricingValue : SelectedOnlinePricingFilter;

        var filtered = _allOnlineCatalogRows.Where(row =>
        {
            var catOk = string.Equals(categoryFilter, AllOnlineCategoriesValue, StringComparison.OrdinalIgnoreCase)
                || string.Equals(categoryFilter, AllCategoryValue, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.Category, categoryFilter, StringComparison.OrdinalIgnoreCase);

            var priceOk = string.Equals(pricingFilter, AllOnlinePricingValue, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pricingFilter, AllCategoryValue, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.PricingTier, pricingFilter, StringComparison.OrdinalIgnoreCase);

            var queryOk = string.IsNullOrWhiteSpace(query)
                || SearchText.Matches(row.DisplayName, query)
                || SearchText.Matches(row.Vendor, query)
                || SearchText.Matches(row.Category, query)
                || SearchText.Matches(row.CategoryLabel, query)
                || SearchText.Matches(row.WingetId, query)
                || SearchText.Matches(row.ShortLicense, query)
                || SearchText.Matches(row.LicenseType, query)
                || SearchText.Matches(row.PricingTier, query)
                || SearchText.Matches(row.Summary, query);

            return catOk && priceOk && queryOk;
        })
        .OrderBy(r => r.Category, TurkishComparer)
        .ThenBy(r => r.DisplayName, TurkishComparer);

        foreach (var item in filtered)
        {
            OnlineCatalogItems.Add(item);
        }

        if (SelectedOnlineEntry is null || !OnlineCatalogItems.Contains(SelectedOnlineEntry))
        {
            SelectedOnlineEntry = OnlineCatalogItems.FirstOrDefault();
        }

        OnPropertyChanged(nameof(OnlineCatalogCountText));
    }

    private void ResetOnlineCatalogFilters()
    {
        _onlineSearchQuery = string.Empty;
        _selectedOnlineCategory = AllOnlineCategoriesValue;
        _selectedOnlinePricingFilter = AllOnlinePricingValue;
        OnPropertyChanged(nameof(OnlineSearchQuery));
        OnPropertyChanged(nameof(SelectedOnlineCategory));
        OnPropertyChanged(nameof(SelectedOnlinePricingFilter));
        LoadCuratedOnlineCatalog();
    }

    private async Task PreloadOnlineCatalogIconsAsync(List<OnlineCatalogRowViewModel> rows)
    {
        var token = _iconLoadCts.Token;
        var tasks = rows.Select(async row =>
        {
            if (token.IsCancellationRequested || row.HasAppIcon) return;
            var domain = row.Entry.EffectiveIconDomain;
            if (string.IsNullOrWhiteSpace(domain)) return;

            var icon = await _iconService.GetIconByDomainAsync(domain, token).ConfigureAwait(false);
            if (icon is not null && !token.IsCancellationRequested && System.Windows.Application.Current is not null)
            {
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => row.AppIcon = icon);
            }
        });

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled on shutdown or refresh.
        }
    }

    private async Task EnrichOnlineEntryWithLiveWinGetDetailsAsync(OnlineCatalogRowViewModel row)
    {
        _liveDetailsCts?.Cancel();
        _liveDetailsCts?.Dispose();
        _liveDetailsCts = new CancellationTokenSource();
        var ct = _liveDetailsCts.Token;

        row.IsLoadingLiveDetails = true;
        try
        {
            var details = await _onlineSearchService.FetchLivePackageDetailsAsync(row.WingetId, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || details is null) return;

            row.ApplyLiveDetails(details);
            OpenSelectedEntryHomepageCommand.RaiseCanExecuteChanged();

            if (!row.HasAppIcon && !string.IsNullOrWhiteSpace(details.HomepageUrl)
                && Uri.TryCreate(details.HomepageUrl, UriKind.Absolute, out var homeUri))
            {
                var icon = await _iconService.GetIconByDomainAsync(homeUri.Host, ct).ConfigureAwait(true);
                if (icon is not null && !ct.IsCancellationRequested)
                {
                    row.AppIcon = icon;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // User selected another row.
        }
        finally
        {
            row.IsLoadingLiveDetails = false;
        }
    }

    private void OpenSelectedEntryHomepage()
    {
        var url = SelectedOnlineEntry?.HomepageUrl;
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.IsLoopback)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowToast(IsTurkish ? "Bağlantı Açılamadı" : "Cannot Open Link", ex.Message, isError: true);
        }
    }

    private void RefreshOnlineCatalogMembership()
    {
        foreach (var row in _allOnlineCatalogRows)
        {
            row.IsInCatalog = IsOnlineEntryInCatalog(row.Entry);
        }
    }

    private bool IsOnlineEntryInCatalog(OnlineCatalogEntry entry)
    {
        var expectedId = new string(entry.WingetId.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return AllPackages.Any(p =>
            string.Equals(p.Id, expectedId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Model.Source.WingetId, entry.WingetId, StringComparison.OrdinalIgnoreCase));
    }

    private async Task SearchOnlineDatabaseAsync()
    {
        var query = OnlineSearchQuery.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            ResetOnlineCatalogFilters();
            return;
        }

        OnlineStatusMessage = IsTurkish
            ? $"Microsoft WinGet & Microsoft Store canlı deposunda '{query}' aranıyor..."
            : $"Searching live Microsoft WinGet & Store repositories for '{query}'...";
        var results = await _onlineSearchService.SearchLiveWinGetAsync(query).ConfigureAwait(true);

        _allOnlineCatalogRows.Clear();
        foreach (var item in WinGetCatalogSearchService.SortAlphabetically(results))
        {
            var row = new OnlineCatalogRowViewModel(item, IsOnlineEntryInCatalog(item));
            row.SetCulture(IsTurkish);
            _allOnlineCatalogRows.Add(row);
        }

        IsLiveWinGetSearchActive = true;
        _selectedOnlineCategory = AllOnlineCategoriesValue;
        _selectedOnlinePricingFilter = AllOnlinePricingValue;
        OnPropertyChanged(nameof(SelectedOnlineCategory));
        OnPropertyChanged(nameof(SelectedOnlinePricingFilter));
        RebuildOnlineCatalogCategories();

        OnlineCatalogItems.Clear();
        foreach (var row in _allOnlineCatalogRows)
        {
            OnlineCatalogItems.Add(row);
        }

        SelectedOnlineEntry = OnlineCatalogItems.FirstOrDefault();
        OnPropertyChanged(nameof(OnlineCatalogCountText));
        OnlineStatusMessage = IsTurkish
            ? $"Canlı Microsoft WinGet & Store aramasında {results.Count} paket bulundu."
            : $"Found {results.Count} live Microsoft WinGet & Store packages.";
    }

    private async Task ApplyStarterBundleAsync(string? bundleKey)
    {
        if (string.IsNullOrWhiteSpace(bundleKey) || IsBusy) return;
        if (!EnsureAdminUnlockedForMutation("Hazır Paket Seti Ekleme")) return;

        var (bundleTitle, wingetIds) = bundleKey.Trim().ToLowerInvariant() switch
        {
            "office" => (
                IsTurkish ? "Ofis Temel Seti" : "Office Essentials",
                new[] { "Google.Chrome", "TheDocumentFoundation.LibreOffice", "geeksoftwareGmbH.PDF24Creator", "7zip.7zip", "Microsoft.Teams", "Zoom.Zoom", "Microsoft.VCRedist.2015+.x64" }),
            "tourism" => (
                IsTurkish ? "Turizm & Otelcilik Seti" : "Tourism & Hospitality Pack",
                new[] { "Google.Chrome", "MicroSIP.MicroSIP", "3CX.Softphone", "DeepL.DeepL", "Cyanfish.NAPS2", "karakun.OpenWebStart", "Oracle.JavaRuntimeEnvironment", "Rakuten.Viber", "9NKSQGP7F2NH" }),
            "smb" => (
                IsTurkish ? "KOBİ & İşletme Seti" : "SMB & Business Pack",
                new[] { "Google.Chrome", "TheDocumentFoundation.LibreOffice", "LubosHasko.Manager", "geeksoftwareGmbH.PDF24Creator", "7zip.7zip", "Canva.Canva", "eMClient.eMClient", "RustDesk.RustDesk" }),
            "cad" => (
                IsTurkish ? "CAD & Mühendislik Seti" : "CAD & Engineering Pack",
                new[] { "Autodesk.DWGTrueView.2027", "Gstarsoft.DWGFastView", "FreeCAD.FreeCAD", "LibreCAD.LibreCAD", "JGraph.Draw", "geeksoftwareGmbH.PDF24Creator", "7zip.7zip" }),
            "it" => (
                IsTurkish ? "IT & Teknik Servis Seti" : "IT & Helpdesk Toolkit",
                new[] { "RustDesk.RustDesk", "AnyDesk.AnyDesk", "PuTTY.PuTTY", "WinSCP.WinSCP", "WiresharkFoundation.Wireshark", "Notepad++.Notepad++", "Microsoft.PowerShell", "CrystalDewWorld.CrystalDiskInfo", "REALiX.HWiNFO" }),
            "security" => (
                IsTurkish ? "Güvenlik & Gizlilik Seti" : "Security & Privacy Pack",
                new[] { "Bitwarden.Bitwarden", "KeePassXCTeam.KeePassXC", "IDRIX.VeraCrypt", "WireGuard.WireGuard", "Mozilla.Firefox.ESR", "Brave.Brave" }),
            _ => (string.Empty, Array.Empty<string>())
        };

        if (wingetIds.Length == 0) return;

        var chosenLang = EffectiveSoftwareLanguage;
        var allKnown = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(_folders.OnlineCatalogFile);
        var byId = allKnown.ToDictionary(e => e.WingetId, StringComparer.OrdinalIgnoreCase);

        var added = 0;
        foreach (var wgId in wingetIds)
        {
            if (!byId.TryGetValue(wgId, out var entry)) continue;
            var pkg = WinGetCatalogSearchService.ToPackageDefinition(entry, chosenLang);
            if (AllPackages.Any(p => string.Equals(p.Id, pkg.Id, StringComparison.OrdinalIgnoreCase))) continue;

            AddPackageViewModel(pkg);
            added++;
        }

        if (added > 0)
        {
            await PersistCatalogAsync().ConfigureAwait(true);
            await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
            RefreshSetEditor();
        }

        var msg = added > 0
            ? (IsTurkish ? $"{bundleTitle}: {added} yeni yazılım kataloğunuza eklendi." : $"{bundleTitle}: added {added} new app(s) to your catalog.")
            : (IsTurkish ? $"{bundleTitle} yazılımlarının tamamı zaten kataloğunuzda bulunuyor." : $"All apps in {bundleTitle} are already in your catalog.");

        OnlineStatusMessage = msg;
        StatusBannerText = msg;
        ShowToast(bundleTitle, msg, isError: false, CatalogTabMine, () => { SelectedNavIndex = 2; SelectedCatalogTabIndex = 0; });
        AppendUiLog("Bilgi", "HazırSet", bundleKey, msg);
    }

    private async Task ImportOnlineEntryAsync(OnlineCatalogRowViewModel? row)
    {
        if (row is null) return;
        if (!EnsureAdminUnlockedForMutation("Online Kataloğa Ekleme")) return;
        var entry = row.Entry;

        try
        {
            // Bundled entries carry a verified scope; live search results have to be asked for theirs.
            if (IsLiveWinGetSearchActive && entry.InstallScope is null && !entry.IsMicrosoftStorePackage)
            {
                OnlineStatusMessage = IsTurkish ? $"'{entry.DisplayName}' için kurulum türü sorgulanıyor..." : $"Checking the install type of '{entry.DisplayName}'...";
                entry = entry with { InstallScope = await _onlineSearchService.ResolveInstallScopeAsync(entry.WingetId).ConfigureAwait(true) };
            }

            var chosenLang = EffectiveSoftwareLanguage;
            var pkg = WinGetCatalogSearchService.ToPackageDefinition(entry, chosenLang);

            var existing = AllPackages.FirstOrDefault(p => string.Equals(p.Id, pkg.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Model = pkg;
            }
            else
            {
                AddPackageViewModel(pkg);
            }

            await PersistCatalogAsync().ConfigureAwait(true);
            row.IsInCatalog = true;
            await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
            RefreshSetEditor();

            var langText = chosenLang.StartsWith("tr", StringComparison.OrdinalIgnoreCase) ? "Türkçe" : "English";
            var msg = IsTurkish
                ? $"'{pkg.DisplayName}' ({langText}) kataloğa eklendi."
                : $"'{pkg.DisplayName}' ({langText}) added to your catalog.";
            OnlineStatusMessage = msg;
            StatusBannerText = msg;
            ShowToast(IsTurkish ? "Kataloğa Eklendi" : "Added to Catalog", msg, isError: false, CatalogTabMine, () => { SelectedNavIndex = 2; SelectedCatalogTabIndex = 0; });
            AppendUiLog("Bilgi", "OnlineKatalog", pkg.Id, $"Kataloğa eklendi: {pkg.DisplayName} ({entry.WingetId}, {chosenLang}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            OnlineStatusMessage = $"Paket eklenemedi: {ex.Message}";
            StatusBannerText = OnlineStatusMessage;
            ShowToast(IsTurkish ? "Paket Eklenemedi" : "Failed to Add", ex.Message, isError: true);
            AppendUiLog("Hata", "OnlineKatalog", entry.WingetId, ex.Message);
        }
    }

    private async Task RemoveOnlineEntryAsync(OnlineCatalogRowViewModel? row)
    {
        if (row is null) return;
        if (!EnsureAdminUnlockedForMutation("Katalogdan Çıkarma")) return;
        var expectedId = new string(row.Entry.WingetId.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        var pkg = AllPackages.FirstOrDefault(p =>
            string.Equals(p.Id, expectedId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Model.Source.WingetId, row.Entry.WingetId, StringComparison.OrdinalIgnoreCase));

        if (pkg is not null)
        {
            await RemovePackageCoreAsync(pkg, askConfirmation: false).ConfigureAwait(true);
        }
    }
}
