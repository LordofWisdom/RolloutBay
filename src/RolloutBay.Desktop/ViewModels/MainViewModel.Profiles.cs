using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Setup;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public string DashboardProfileSearchQuery
    {
        get => _dashboardProfileSearchQuery;
        set { if (SetProperty(ref _dashboardProfileSearchQuery, value)) ApplyDashboardProfileFilter(); }
    }

    public string ProfileSearchQuery
    {
        get => _profileSearchQuery;
        set { if (SetProperty(ref _profileSearchQuery, value)) ApplyProfileFilter(); }
    }

    public string ProfileCountText => IsTurkish
        ? $"{FilteredProfiles.Count} / {AllProfiles.Count} paket"
        : $"{FilteredProfiles.Count} / {AllProfiles.Count} sets";

    public string ProfilePackageSearchQuery
    {
        get => _profilePackageSearchQuery;
        set { if (SetProperty(ref _profilePackageSearchQuery, value)) ApplyProfilePackageToggleFilter(); }
    }

    public string ProfileSelectedPackageCountText => IsTurkish
        ? $"{ProfilePackageToggles.Count(t => t.IsIncluded)} / {ProfilePackageToggles.Count} yazılım seçili"
        : $"{ProfilePackageToggles.Count(t => t.IsIncluded)} / {ProfilePackageToggles.Count} apps selected";

    private void RefreshProfileSummaries()
    {
        var nameById = AllPackages.ToDictionary(
            p => p.Id,
            p => InstalledSoftwareDetector.NormalizeDisplayNameForLookup(p.DisplayName),
            StringComparer.OrdinalIgnoreCase);

        foreach (var profile in AllProfiles)
        {
            if (profile.IsLocked)
            {
                profile.AssignedSoftwareSummary = profile.PackageCountLabel;
                continue;
            }

            if (profile.Model.PackageIds.Count == 0)
            {
                profile.AssignedSoftwareSummary = IsTurkish ? "Henüz yazılım atanmadı" : "No apps assigned yet";
                continue;
            }

            var resolvedNames = profile.Model.PackageIds
                .Select(id => nameById.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : id)
                .ToList();

            profile.AssignedSoftwareSummary = resolvedNames.Count <= 4
                ? string.Join(" · ", resolvedNames)
                : string.Join(" · ", resolvedNames.Take(4)) + $" +{resolvedNames.Count - 4}";
        }
    }

    private static void SyncCategoryCollection(ObservableCollection<string> target, List<string> desired)
    {
        for (var i = target.Count - 1; i >= 1; i--)
        {
            if (!desired.Contains(target[i], StringComparer.OrdinalIgnoreCase)) target.RemoveAt(i);
        }

        foreach (var item in desired)
        {
            if (!target.Contains(item, StringComparer.OrdinalIgnoreCase)) target.Add(item);
        }
    }

    private void ApplyProfileFilter()
    {
        var matches = new List<DepartmentProfileViewModel>();
        var query = ProfileSearchQuery.Trim();

        foreach (var profile in AllProfiles)
        {
            var queryMatch = string.IsNullOrWhiteSpace(query)
                || SearchText.Matches(profile.Name, query)
                || SearchText.Matches(profile.DisplayName, query)
                || SearchText.Matches(profile.Category, query)
                || SearchText.Matches(profile.Description, query)
                || SearchText.Matches(profile.WorkflowNotes, query);

            if (queryMatch) matches.Add(profile);
        }

        ListSync.Apply(FilteredProfiles, matches);

        // The list drops its selection when the row is filtered out; mark the row again once it is back.
        OnPropertyChanged(nameof(SelectedProfileForEdit));
        OnPropertyChanged(nameof(ProfileCountText));
    }

    private void ApplyDashboardProfileFilter()
    {
        var matches = new List<DepartmentProfileViewModel>();
        var query = DashboardProfileSearchQuery.Trim();

        foreach (var profile in AllProfiles)
        {
            var queryMatch = string.IsNullOrWhiteSpace(query)
                || SearchText.Matches(profile.Name, query)
                || SearchText.Matches(profile.DisplayName, query)
                || SearchText.Matches(profile.Category, query)
                || SearchText.Matches(profile.Description, query)
                || SearchText.Matches(profile.AssignedSoftwareSummary, query);

            if (profile.CanBeChosen && queryMatch) matches.Add(profile);
        }

        ListSync.Apply(DashboardFilteredProfiles, matches);
        ArrangeSetGroups(matches);

        OnPropertyChanged(nameof(ShowNoSetMatch));
    }

    private void ApplyProfilePackageToggleFilter()
    {
        FilteredProfilePackageToggles.Clear();
        var query = ProfilePackageSearchQuery.Trim();

        foreach (var item in ProfilePackageToggles)
        {
            if (string.IsNullOrWhiteSpace(query)
                || SearchText.Matches(item.DisplayName, query)
                || SearchText.Matches(item.Category, query))
            {
                FilteredProfilePackageToggles.Add(item);
            }
        }

        OnPropertyChanged(nameof(ProfileSelectedPackageCountText));
    }

    private async Task DuplicateSelectedProfileAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Paket Çoğaltma")) return;
        if (SelectedProfileForEdit is null or { IsLocked: true }) return;

        var src = SelectedProfileForEdit.Model;
        var baseId = SanitizeId($"{src.Id}-kopya");
        var candidateId = baseId;
        var counter = 2;
        while (AllProfiles.Any(p => string.Equals(p.Id, candidateId, StringComparison.OrdinalIgnoreCase)))
        {
            candidateId = $"{baseId}-{counter++}";
        }

        var copySuffixTr = counter > 2 ? $" (Kopya {counter - 1})" : " (Kopya)";
        var copySuffixEn = counter > 2 ? $" (Copy {counter - 1})" : " (Copy)";
        var cloned = src with
        {
            Id = candidateId,
            Name = src.Name + copySuffixTr,
            NameEn = (string.IsNullOrWhiteSpace(src.NameEn) ? src.Name : src.NameEn) + copySuffixEn,
            PackageIds = src.PackageIds.ToList()
        };

        // The copy keeps the password: without it, copying would be a way around the lock.
        if (_setKeys.TryGetValue(src.Id, out var key)) _setKeys[candidateId] = key.Copy();
        var vm = new DepartmentProfileViewModel(cloned);
        vm.SetCulture(IsTurkish);
        AllProfiles.Add(vm);

        try
        {
            await PersistAllProtectedOrPlaintextAsync(saveCatalog: false, saveProfiles: true, saveSettings: false).ConfigureAwait(true);
        }
        catch
        {
            AllProfiles.Remove(vm);
            ForgetSetKey(candidateId);
            throw;
        }

        RefreshProfileSummaries();
        ApplyProfileFilter();
        ApplyDashboardProfileFilter();
        ShowSet(vm);

        var msg = IsTurkish
            ? $"'{src.Name}' paketi '{cloned.Name}' olarak çoğaltıldı ({cloned.PackageIds.Count} yazılım)."
            : $"Duplicated '{src.Name}' as '{cloned.Name}' ({cloned.PackageIds.Count} apps).";
        StatusBannerText = msg;
        ShowToast(IsTurkish ? "Paket çoğaltıldı" : "Set duplicated", msg, isError: false);
        AppendUiLog("Bilgi", "ProfilÇoğalt", "-", msg);
    }

    private Task ApplyDepartmentTemplateAsync(string? templateKey) => ApplyDepartmentTemplateAsync(templateKey, showInSetup: false);

    private async Task ApplyDepartmentTemplateAsync(string? templateKey, bool showInSetup)
    {
        if (string.IsNullOrWhiteSpace(templateKey) || IsBusy) return;
        if (!EnsureAdminUnlockedForMutation("Hazır Paket Şablonu Oluşturma")) return;

        var (profileId, nameTr, nameEn, category, descTr, descEn, notes, wingetIds) = templateKey.Trim().ToLowerInvariant() switch
        {
            "office" => (
                "template-office-standard",
                "Ofis Standart Bilgisayar",
                "Standard Office Workstation",
                "Ofis & İdari",
                "Günlük ofis çalışanları için tarayıcı, belge/PDF, arşiv, toplantı ve sistem bileşenleri.",
                "Browser, document/PDF tools, archiver, conferencing, and runtimes for everyday office staff.",
                "Kurulum sonrası tarayıcı yer imleri ve kurumsal e-posta profilini doğrulayın.",
                new[] { "Google.Chrome", "TheDocumentFoundation.LibreOffice", "geeksoftwareGmbH.PDF24Creator", "7zip.7zip", "Microsoft.Teams", "Zoom.Zoom", "Microsoft.VCRedist.2015+.x64" }),
            "hotel" => (
                "template-hotel-reception",
                "Otel Resepsiyon & Turizm",
                "Hotel Front Desk & Hospitality",
                "Turizm & Konaklama",
                "Resepsiyon, ön büro ve rezervasyon masaları için VoIP, çeviri, tarayıcı, Java/OpenWebStart (OPERA) ve mesajlaşma seti.",
                "Front-desk toolkit with VoIP, DeepL translation, NAPS2 ID scanning, OpenWebStart/Java (OPERA PMS), and guest messaging.",
                "OPERA PMS / ElektraWeb / KBS ekranları için OpenWebStart ve kimlik tarayıcı (NAPS2) bağlantısını test edin.",
                new[] { "Google.Chrome", "MicroSIP.MicroSIP", "3CX.Softphone", "DeepL.DeepL", "Cyanfish.NAPS2", "karakun.OpenWebStart", "Oracle.JavaRuntimeEnvironment", "Rakuten.Viber", "9NKSQGP7F2NH" }),
            "accounting" => (
                "template-accounting-finance",
                "Muhasebe & Finans Birimi",
                "Accounting & Finance",
                "Finans & Muhasebe",
                "Mali işler ve muhasebe personeli için tablo, PDF, e-belge düzenleme ve ön muhasebe araçları.",
                "Spreadsheets, PDF utilities, archiver, and accounting software tailored for finance teams.",
                "E-Fatura / mali mühür sürücüleri ve kurumsal muhasebe paylaşım klasörünü doğrulayın.",
                new[] { "Google.Chrome", "TheDocumentFoundation.LibreOffice", "LubosHasko.Manager", "geeksoftwareGmbH.PDF24Creator", "7zip.7zip", "Adobe.Acrobat.Reader.64-bit", "Notepad++.Notepad++" }),
            "it" => (
                "template-it-helpdesk",
                "IT & Teknik Servis",
                "IT & Helpdesk",
                "BT & Altyapı",
                "Sistem yöneticileri ve destek ekipleri için uzak erişim, SSH/SFTP, ağ analizi ve donanım teşhis seti.",
                "Remote support, SSH/SFTP, packet analysis, PowerShell 7, and hardware diagnostics for IT engineers.",
                "Yalnızca BT personeline atayın; isterseniz Kilitli Modda gizli olarak işaretleyin.",
                new[] { "RustDesk.RustDesk", "AnyDesk.AnyDesk", "PuTTY.PuTTY", "WinSCP.WinSCP", "WiresharkFoundation.Wireshark", "Notepad++.Notepad++", "Microsoft.PowerShell", "CrystalDewWorld.CrystalDiskInfo", "REALiX.HWiNFO" }),
            _ => (string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, Array.Empty<string>())
        };

        if (string.IsNullOrWhiteSpace(profileId) || wingetIds.Length == 0) return;
        if (!await ConfirmLeaveSetAsync().ConfigureAwait(true)) return;

        // Somebody may have changed the set since it was made from the template; it is opened, never replaced.
        if (AllProfiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase)) is { } made)
        {
            ShowSet(made);
            ShowToast(L["Sets.TemplateExistsTitle"], string.Format(CultureInfo.CurrentCulture, L["Sets.TemplateExists"], made.DisplayName), isError: false);
            return;
        }

        var chosenLang = EffectiveSoftwareLanguage;
        var allKnown = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(_folders.OnlineCatalogFile);
        var byWingetId = allKnown.ToDictionary(e => e.WingetId, StringComparer.OrdinalIgnoreCase);

        var assignedPkgIds = new List<string>();
        var addedToCatalog = 0;

        foreach (var wgId in wingetIds)
        {
            if (!byWingetId.TryGetValue(wgId, out var entry)) continue;
            var pkgDef = WinGetCatalogSearchService.ToPackageDefinition(entry, chosenLang);
            var existingPkg = AllPackages.FirstOrDefault(p =>
                string.Equals(p.Id, pkgDef.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Model.Source.WingetId, wgId, StringComparison.OrdinalIgnoreCase));

            if (existingPkg is null)
            {
                AddPackageViewModel(pkgDef);
                assignedPkgIds.Add(pkgDef.Id);
                addedToCatalog++;
            }
            else
            {
                assignedPkgIds.Add(existingPkg.Id);
            }
        }

        var profileModel = new DepartmentProfile
        {
            Id = profileId,
            Name = nameTr,
            NameEn = nameEn,
            Category = category,
            Description = descTr,
            DescriptionEn = descEn,
            WorkflowNotes = notes,
            VisibleInLockedMode = !string.Equals(templateKey.Trim(), "it", StringComparison.OrdinalIgnoreCase),
            PackageIds = assignedPkgIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            OptionalPackageIds = []
        };

        var createdVm = new DepartmentProfileViewModel(profileModel);
        createdVm.SetCulture(IsTurkish);
        AllProfiles.Add(createdVm);

        _catalog = new SoftwareCatalog
        {
            SchemaVersion = _catalog.SchemaVersion,
            Packages = AllPackages.Select(p => p.Model).ToList()
        };

        await PersistAllProtectedOrPlaintextAsync(saveCatalog: true, saveProfiles: true, saveSettings: false).ConfigureAwait(true);

        RebuildCatalogCategories();
        ApplyCatalogFilter();
        RefreshOnlineCatalogMembership();
        RefreshProfileSummaries();
        ApplyProfileFilter();
        ApplyDashboardProfileFilter();
        await ScanLocalSourcesAsync().ConfigureAwait(true);
        await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
        AppendUiLog("Bilgi", "DepartmanŞablonu", profileId, $"{profileModel.PackageIds.Count} yazılım, {addedToCatalog} yeni.");
        if (showInSetup)
        {
            ApplyDepartmentProfileAndPrepare(createdVm);
            return;
        }

        ShowSet(createdVm);

        var title = IsTurkish ? nameTr : nameEn;
        var msg = IsTurkish
            ? $"'{title}' şablon paketi hazır ({profileModel.PackageIds.Count} yazılım atandı, {addedToCatalog} yeni paket kataloğa eklendi)."
            : $"Template set '{title}' ready ({profileModel.PackageIds.Count} apps assigned, {addedToCatalog} new apps added to catalog).";
        StatusBannerText = msg;
        ShowToast(
            IsTurkish ? "Hazır Paket Şablonu Oluşturuldu" : "Template set ready",
            msg,
            isError: false,
            LabelApplyProfile,
            () => ApplyDepartmentProfileAndPrepare(createdVm));
    }

    private async Task DeleteSelectedProfileAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Paket Silme")) return;
        if (SelectedProfileForEdit is null) return;

        var removed = SelectedProfileForEdit;
        var confirm = MessageBox.Show(
            removed.HasPassword
                ? string.Format(CultureInfo.CurrentCulture, L["SetPassword.DeleteLocked"], removed.DisplayName)
                : IsTurkish
                ? $"'{removed.Name}' paketi silinsin mi?\n\n(Bu işlem katalogdaki yazılımları veya bilgisayardaki programları silmez; yalnızca paket tanımını kaldırır.)"
                : $"Delete set '{removed.Name}'?\n\n(This does not delete catalog packages or installed software; it only removes the set definition.)",
            IsTurkish ? "Paketi Sil" : "Delete Set",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        // Otherwise the apps that the password hid would now be readable in the catalog.
        var hiddenApps = removed is { HasPassword: true, IsLocked: false } ? SetPassword.Close(removed.Id, CurrentCatalog(), CurrentSets(), _setKeys).AppsToRemove : null;
        var position = AllProfiles.IndexOf(removed);
        var removedApps = AllPackages.Where(p => hiddenApps?.Contains(p.Id) == true).ToList();
        AllProfiles.Remove(removed);
        _setKeys.Remove(removed.Id, out var key);
        foreach (var app in removedApps) AllPackages.Remove(app);
        try
        {
            await PersistAllProtectedOrPlaintextAsync(saveCatalog: removedApps.Count > 0, saveProfiles: true, saveSettings: false).ConfigureAwait(true);
        }
        catch
        {
            // Otherwise the next save would delete the set without a word.
            AllProfiles.Insert(Math.Min(position, AllProfiles.Count), removed);
            foreach (var app in removedApps) AllPackages.Add(app);
            if (key is not null) _setKeys[removed.Id] = key;
            throw;
        }

        key?.Dispose();
        if (removedApps.Count > 0)
        {
            if (SelectedPackageForEdit is { } edited && removedApps.Contains(edited)) SelectedPackageForEdit = AllPackages.FirstOrDefault();
            ShowChangedSets();
        }

        ShowSet(AllProfiles.FirstOrDefault());

        ApplyProfileFilter();
        ApplyDashboardProfileFilter();
        StatusBannerText = IsTurkish ? $"'{removed.Name}' paketi silindi." : $"Set '{removed.Name}' deleted.";
        ShowToast(
            IsTurkish ? "Paket silindi" : "Set deleted",
            IsTurkish ? $"'{removed.Name}' paketi kaldırıldı." : $"Set '{removed.Name}' removed.",
            isError: false);
        AppendUiLog("Uyarı", "ProfilSil", "-", $"Paket silindi: '{removed.Name}'.");
    }

    private bool SelectPackagesForProfile(DepartmentProfileViewModel profile)
    {
        if (profile.PackageCount == 0)
        {
            if (!IsDepartmentsTabLocked)
            {
                SelectedNavIndex = AppPage.Sets;
                SelectedProfileForEdit = profile;
            }

            ShowToast(
                IsTurkish ? "Paket henüz boş" : "Set is empty",
                IsTurkish
                    ? $"'{profile.Name}' paketine henüz yazılım atanmamış. Sağ panelden yazılım seçip 'Paketi kaydet'e basın."
                    : $"No apps assigned to '{profile.Name}' yet. Select apps on the right panel and click Save set.",
                isError: true);
            return false;
        }

        var idSet = new HashSet<string>(profile.Model.PackageIds, StringComparer.OrdinalIgnoreCase);
        _isApplyingSelection = true;
        foreach (var pkg in AllPackages)
        {
            pkg.IsSelected = idSet.Contains(pkg.Id);
        }

        _isApplyingSelection = false;

        ApplyCatalogFilter();
        OnPropertyChanged(nameof(SelectedPackageCount));
        OnPropertyChanged(nameof(HasSelectedPackages));
        return true;
    }

    private void ApplyDepartmentProfileAndPrepare(object? parameter)
    {
        if (parameter is not DepartmentProfileViewModel profile) return;
        if (IsDeploying) return;
        if (profile.IsLocked)
        {
            AskSetPassword(profile, () => ApplyDepartmentProfileAndPrepare(profile));
            return;
        }

        DismissToast();
        ChooseSet(profile);
        AppendUiLog("Bilgi", "PaketSeç", "-", $"'{profile.Name}' paketi seçildi ({SelectedPackageCount} yazılım).");
        SelectedNavIndex = AppPage.Setup;
    }
}
