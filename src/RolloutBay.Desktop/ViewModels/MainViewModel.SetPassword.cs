using System.Collections.ObjectModel;
using System.Globalization;
using RolloutBay.Application.Setup;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Desktop.ViewModels;

public enum SetPasswordTask
{
    Open,
    Create,
    Change,
    Remove
}

/// <summary>Sets that ask for a password: entering, setting, changing and removing it, and closing the set again.</summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan SetIdleLimit = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, SetKey> _setKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly SetPasswordGate _setGate = new();
    private HashSet<string> _readableOnDisk = [];
    private bool _hasStoredPasswords;
    private IReadOnlySet<string> _passwordMarks = new HashSet<string>();
    private DateTimeOffset _lastInteraction = DateTimeOffset.UtcNow;
    private DepartmentProfileViewModel? _passwordSet;
    private Action? _afterOpening;
    private SetPasswordTask _setPasswordTask;
    private string _setPasswordError = string.Empty;
    private bool _isSetPasswordBusy;

    /// <summary>The sets of the home page, sorted by group.</summary>
    public ObservableCollection<SetGroup<DepartmentProfileViewModel>> SetupGroups { get; } = [];

    /// <summary>Names of the groups that exist, offered below the text field.</summary>
    public IReadOnlyList<string> SetGroupChoices => AllProfiles.Select(p => p.Category.Trim()).Distinct(TurkishComparer)
        .Where(name => !TurkishComparer.Equals(name, EditProfileCategory.Trim())).Take(12).ToList();

    public RelayCommand ChooseSetGroupCommand { get; private set; } = null!;
    public RelayCommand OpenLockedSetCommand { get; private set; } = null!;
    public RelayCommand AskSetPasswordTaskCommand { get; private set; } = null!;
    public RelayCommand CloseSetPasswordCommand { get; private set; } = null!;
    public RelayCommand LockSetNowCommand { get; private set; } = null!;

    public bool IsSetPasswordOpen => _passwordSet is not null;
    public bool AsksCurrentSetPassword => _setPasswordTask != SetPasswordTask.Create;
    public bool AsksNewSetPassword => _setPasswordTask is SetPasswordTask.Create or SetPasswordTask.Change;
    public string SetPasswordTitle => _passwordSet?.DisplayName ?? string.Empty;
    public string SetPasswordDetail => L[$"SetPassword.{_setPasswordTask}.Detail"];
    public string SetPasswordAction => L[$"SetPassword.{_setPasswordTask}.Action"];
    public string CurrentSetPasswordLabel => L[_setPasswordTask == SetPasswordTask.Change ? "SetPassword.Current" : "SetPassword.Password"];
    public bool HasSetPasswordError => SetPasswordError.Length > 0;

    public string SetPasswordError
    {
        get => _setPasswordError;
        private set
        {
            if (SetProperty(ref _setPasswordError, value)) OnPropertyChanged(nameof(HasSetPasswordError));
        }
    }

    public bool IsSetPasswordBusy
    {
        get => _isSetPasswordBusy;
        private set
        {
            if (SetProperty(ref _isSetPasswordBusy, value)) OnPropertyChanged(nameof(CanSubmitSetPassword));
        }
    }

    public bool CanSubmitSetPassword => !IsSetPasswordBusy;

    public bool IsEditedSetLocked => SelectedProfileForEdit is { IsLocked: true };
    public bool HasEditedSetPassword => SelectedProfileForEdit is { HasPassword: true };
    public bool ShowSetPasswordActions => ShowSetActions && HasEditedSetPassword;
    public bool ShowCreateSetPassword => ShowSetActions && !HasEditedSetPassword;
    public bool ShowSaveBeforePassword => !ShowSetActions;
    public string SetPasswordState => L[HasEditedSetPassword ? "SetPassword.State.On" : "SetPassword.State.Off"];

    private void InitializeSetPasswords()
    {
        ChooseSetGroupCommand = new RelayCommand(name => EditProfileCategory = name as string ?? EditProfileCategory);
        OpenLockedSetCommand = new RelayCommand(() =>
        {
            if (SelectedProfileForEdit is { IsLocked: true } set) AskSetPassword(set, null);
        });
        AskSetPasswordTaskCommand = new RelayCommand(task =>
        {
            if (task is not SetPasswordTask wanted || SelectedProfileForEdit is not { IsLocked: false } set || !ShowSetActions) return;
            if (EnsureAdminUnlockedForMutation("Paket Şifresi")) ShowSetPassword(set, wanted, null);
        });
        CloseSetPasswordCommand = new RelayCommand(CloseSetPassword);
        LockSetNowCommand = new RelayCommand(() =>
        {
            if (SelectedProfileForEdit is { HasPassword: true, IsLocked: false } set && ShowSetActions && !TellIfBusy()) LockSet(set);
        });
    }

    private void AskSetPassword(DepartmentProfileViewModel set, Action? afterOpening)
    {
        if (!TellIfBusy()) ShowSetPassword(set, SetPasswordTask.Open, afterOpening);
    }

    private void ShowSetPassword(DepartmentProfileViewModel set, SetPasswordTask task, Action? afterOpening)
    {
        DismissToast();
        (_passwordSet, _setPasswordTask, _afterOpening) = (set, task, afterOpening);
        SetPasswordError = string.Empty;
        NotifySetPasswordDialog();
    }

    private void CloseSetPassword()
    {
        if (_passwordSet is null) return;
        (_passwordSet, _afterOpening) = (null, null);
        SetPasswordError = string.Empty;
        NotifySetPasswordDialog();
    }

    /// <summary>The window passes the texts of its password fields, which are never bound or stored.</summary>
    public async Task SubmitSetPasswordAsync(string current, string wanted, string repeated)
    {
        if (_passwordSet is not { } set || IsSetPasswordBusy) return;
        if (IsBusy)
        {
            SetPasswordError = StillBusyText;
            return;
        }

        if (AsksNewSetPassword)
        {
            if (!AdminLockService.EvaluatePassphraseStrength(wanted).IsAcceptable)
            {
                SetPasswordError = L["SetPassword.Weak"];
                return;
            }

            if (!string.Equals(wanted, repeated, StringComparison.Ordinal))
            {
                SetPasswordError = L["SetPassword.Mismatch"];
                return;
            }
        }

        if (AsksCurrentSetPassword && _setGate.WaitFor(set.Id) is { Ticks: > 0 } wait)
        {
            SetPasswordError = string.Format(CultureInfo.CurrentCulture, L["SetPassword.Wait"], Math.Ceiling(wait.TotalSeconds));
            return;
        }

        IsSetPasswordBusy = true;
        SetPasswordError = string.Empty;
        try
        {
            if (_setPasswordTask == SetPasswordTask.Open)
            {
                await OpenSetAsync(set, current).ConfigureAwait(true);
                return;
            }

            var key = _setKeys.GetValueOrDefault(set.Id);
            if (AsksCurrentSetPassword)
            {
                if (key is null) return;
                if (!await Task.Run(() => key.Matches(current)).ConfigureAwait(true))
                {
                    RefuseSetPassword(set);
                    return;
                }

                _setGate.Succeeded(set.Id);
            }

            var newKey = AsksNewSetPassword ? await Task.Run(() => SetPassword.CreateKey(wanted)).ConfigureAwait(true) : null;
            // The idle lock may have replaced the sets in the meantime.
            if (!ReferenceEquals(_passwordSet, set)) return;
            await SaveSetPasswordAsync(set, newKey).ConfigureAwait(true);
        }
        finally
        {
            IsSetPasswordBusy = false;
        }
    }

    private void RefuseSetPassword(DepartmentProfileViewModel set)
    {
        _setGate.Failed(set.Id);
        AppendUiLog("Uyarı", "PaketŞifresi", "-", $"'{set.Name}' için yanlış şifre girildi.");
        SetPasswordError = L["SetPassword.Wrong"];
    }

    private async Task OpenSetAsync(DepartmentProfileViewModel set, string password)
    {
        var model = set.Model;
        var opened = await Task.Run(() => SetPassword.TryOpen(model, password)).ConfigureAwait(true);
        if (!ReferenceEquals(_passwordSet, set) || IsBusy)
        {
            opened?.Key.Dispose();
            return;
        }

        if (opened is null)
        {
            RefuseSetPassword(set);
            return;
        }

        _setGate.Succeeded(set.Id);
        opened = opened with { Packages = MapImportedPaths(new SoftwareCatalog { Packages = opened.Packages }).Packages };
        var catalog = CurrentCatalog();
        var useSetVersions = ConfirmReplacing(
            SetPassword.Differences(catalog, opened).Select(d => $"• {d.DisplayName} ({d.PackageId}): {FieldNames(d.Fields)}").ToList(),
            "SetPassword.Versions",
            suggested: true, // Somebody who only presses Enter must not get what another person wrote into the open catalog.
            isLogged: false);
        // The question lets the idle lock run.
        if (!ReferenceEquals(_passwordSet, set) || IsBusy || SetPassword.Join(CurrentCatalog(), opened, useSetVersions) is not { } joined)
        {
            opened.Key.Dispose();
            SetPasswordError = L["SetPassword.Damaged"];
            return;
        }

        _setKeys[set.Id] = opened.Key;
        _lastInteraction = DateTimeOffset.UtcNow;
        var shown = AllPackages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var package in joined.Packages)
        {
            if (shown.TryGetValue(package.Id, out var current))
            {
                if (ReferenceEquals(current.Model, package)) continue;
                AllPackages.Remove(current);
                if (ReferenceEquals(SelectedPackageForEdit, current)) SelectedPackageForEdit = null;
            }

            AddPackageViewModel(package);
        }

        var known = joined.Packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        set.Model = opened.Set with
        {
            PackageIds = opened.Set.PackageIds.Where(known.Contains).ToList(),
            OptionalPackageIds = opened.Set.OptionalPackageIds.Where(known.Contains).ToList()
        };

        var goOn = _afterOpening;
        CloseSetPassword();
        await ScanLocalSourcesAsync().ConfigureAwait(true);
        await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
        ShowChangedSets();
        AppendUiLog("Bilgi", "PaketŞifresi", "-", $"'{set.Name}' şifreyle açıldı.");
        if (set.Model.PackageIds.Count < opened.Set.PackageIds.Count) ShowToast(set.DisplayName, L["SetPassword.AppsMissing"], isError: true);
        if (!set.IsLocked) goOn?.Invoke();
    }

    /// <param name="key">Null removes the password.</param>
    private async Task SaveSetPasswordAsync(DepartmentProfileViewModel set, SetKey? key)
    {
        var (oldModel, oldKey, task) = (set.Model, _setKeys.GetValueOrDefault(set.Id), _setPasswordTask);
        set.Model = oldModel with { Protection = key is null ? null : SetProtection.Pending };
        if (key is null) _setKeys.Remove(set.Id);
        else _setKeys[set.Id] = key;

        try
        {
            await PersistAllProtectedOrPlaintextAsync(saveCatalog: true, saveProfiles: true, saveSettings: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            set.Model = oldModel;
            if (oldKey is null) _setKeys.Remove(set.Id);
            else _setKeys[set.Id] = oldKey;
            key?.Dispose();
            SetPasswordError = LocalizeErrorText(SecretRedactor.Redact(ex.Message));
            AppendUiLog("Hata", "PaketŞifresi", "-", ex.Message);
            return;
        }

        oldKey?.Dispose();
        CloseSetPassword();
        ShowChangedSets();
        ShowToast(set.DisplayName, L[$"SetPassword.{task}.Done"]);
        AppendUiLog("Bilgi", "PaketŞifresi", "-", $"'{set.Name}': {task}");
    }

    /// <summary>Closes a set again. Its apps disappear from the screen; nothing on the disk changes.</summary>
    private void LockSet(DepartmentProfileViewModel set)
    {
        var (closed, appsToRemove) = SetPassword.Close(set.Id, CurrentCatalog(), CurrentSets(), _setKeys);
        var names = AllPackages.Where(p => appsToRemove.Contains(p.Id)).Select(p => p.Model.DisplayName).ToList();
        ForgetSetKey(set.Id);
        set.Model = closed;
        foreach (var app in AllPackages.Where(p => appsToRemove.Contains(p.Id)).ToList()) AllPackages.Remove(app);
        if (SelectedPackageForEdit is { } edited && appsToRemove.Contains(edited.Id)) SelectedPackageForEdit = AllPackages.FirstOrDefault();
        if (ReferenceEquals(_setupSet, set) || SetupRows.Any(r => appsToRemove.Contains(r.App.Id))) ResetSetup(chooseSingleSet: false);
        HideFromLog(names, appsToRemove);
        ShowChangedSets();
        AppendUiLog("Bilgi", "PaketŞifresi", "-", $"'{set.Name}' kilitlendi.");
    }

    /// <summary>The list of events on the screen also goes into the diagnostic report.</summary>
    private void HideFromLog(List<string> names, IReadOnlySet<string> ids)
    {
        bool IsAbout(UiLogRow row) => ids.Contains(row.PackageId)
            || names.Concat(ids).Any(name => row.Message.Contains(name, StringComparison.OrdinalIgnoreCase));
        foreach (var rows in new[] { LogRows, FilteredLogRows })
        {
            foreach (var row in rows.Where(IsAbout).ToList()) rows.Remove(row);
        }
    }

    /// <summary>Somebody who walks away leaves nothing open. Running work and unsaved edits are not interrupted.</summary>
    private void LockIdleSets()
    {
        if (_setKeys.Count == 0) return;
        if (IsBusy || HasUnsavedSet || IsSetPasswordBusy)
        {
            if (IsBusy) _lastInteraction = DateTimeOffset.UtcNow; // The result stays readable for a while.
            return;
        }

        if (DateTimeOffset.UtcNow - _lastInteraction < SetIdleLimit) return;
        CloseSetPassword();
        foreach (var set in AllProfiles.Where(p => p is { HasPassword: true, IsLocked: false }).ToList()) LockSet(set);
        ShowToast(L["SetPassword.Locked.Title"], L["SetPassword.Locked.Idle"]);
    }

    private void ShowChangedSets()
    {
        _catalog = CurrentCatalog();
        RebuildCatalogCategories();
        ApplyCatalogFilter();
        RefreshOnlineCatalogMembership();
        OnPropertyChanged(nameof(TotalPackageCount));
        OnPropertyChanged(nameof(IsCatalogEmpty));
        OnPropertyChanged(nameof(HasCatalogPackages));
        OnPropertyChanged(nameof(SelectedPackageCount));
        OnPropertyChanged(nameof(HasSelectedPackages));
        RefreshProfileSummaries();
        ApplyProfileFilter();
        ApplyDashboardProfileFilter();
        RefreshSetEditor();
        RefreshCommandStates();
        NotifySetPasswordChanged();
        RefreshSetup();
    }

    private void ArrangeSetGroups(List<DepartmentProfileViewModel> sets)
    {
        var groups = SetGroups.Arrange(sets, s => s.Category);
        // Rebuilding the same cards would take the keyboard focus away from them.
        if (groups.Count == SetupGroups.Count && groups.Zip(SetupGroups).All(p => p.First.Title == p.Second.Title && p.First.Sets.SequenceEqual(p.Second.Sets))) return;
        SetupGroups.Clear();
        foreach (var group in groups) SetupGroups.Add(group);
    }

    private SoftwareCatalog CurrentCatalog() => new() { SchemaVersion = _catalog.SchemaVersion, Packages = AllPackages.Select(p => p.Model).ToList() };

    private DepartmentProfileCatalog CurrentSets() => new() { SchemaVersion = "1.0", Profiles = AllProfiles.Select(p => p.Model).ToList() };

    /// <summary>The only form in which catalog and sets may leave the memory: sets with a password are encrypted.</summary>
    private (SoftwareCatalog Catalog, DepartmentProfileCatalog Sets) StoredCatalogAndSets() => SetPassword.ForStorage(CurrentCatalog(), CurrentSets(), _setKeys);

    private async Task SaveCatalogAndSetsAsync(bool saveCatalog, bool saveSets)
    {
        var (catalog, sets) = StoredCatalogAndSets();
        var (catalogPath, setsPath) = (ResolveDataPath(_settings.CatalogFilePath), ResolveDataPath(_settings.ProfilesFilePath));
        var hasPasswords = sets.Profiles.Any(s => s.HasPassword);
        if (!(await _catalogService.ReadPasswordMarksAsync(setsPath).ConfigureAwait(true)).IsSubsetOf(_passwordMarks))
        {
            // Saving would write that set back without its password, or with the old one.
            throw new InvalidOperationException(L["SetPassword.ChangedElsewhere"]);
        }

        if (hasPasswords || _hasStoredPasswords)
        {
            // Apps move between the two files. First a catalog with the apps of both states: if the PC stops in between, no set
            // points to a missing app and no app is lost.
            var readable = catalog.Packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var both = CurrentCatalog().Packages.Where(p => readable.Contains(p.Id) || _readableOnDisk.Contains(p.Id)).ToList();
            if (both.Count > readable.Count) await _catalogService.SaveCatalogAsync(catalogPath, new SoftwareCatalog { SchemaVersion = catalog.SchemaVersion, Packages = both }).ConfigureAwait(true);
            else await _catalogService.SaveCatalogAsync(catalogPath, catalog).ConfigureAwait(true);
            (saveCatalog, saveSets) = (both.Count > readable.Count, true);
        }

        if (saveSets)
        {
            await _catalogService.SaveProfilesAsync(setsPath, sets).ConfigureAwait(true);
            // At once: if the next file fails, the disk already has these passwords, and this window wrote them.
            _passwordMarks = SetPassword.MarksOf(sets);
            _hasStoredPasswords |= hasPasswords;
        }

        if (saveCatalog) await _catalogService.SaveCatalogAsync(catalogPath, catalog).ConfigureAwait(true);
        _readableOnDisk = catalog.Packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _hasStoredPasswords = hasPasswords;
    }

    private void ForgetSetKey(string setId)
    {
        if (_setKeys.Remove(setId, out var key)) key.Dispose();
    }

    private void ForgetSetKeys()
    {
        CloseSetPassword();
        foreach (var key in _setKeys.Values) key.Dispose();
        _setKeys.Clear();
    }

    private void NotifySetPasswordDialog()
    {
        OnPropertyChanged(nameof(AsksCurrentSetPassword));
        OnPropertyChanged(nameof(AsksNewSetPassword));
        OnPropertyChanged(nameof(SetPasswordTitle));
        OnPropertyChanged(nameof(SetPasswordDetail));
        OnPropertyChanged(nameof(SetPasswordAction));
        OnPropertyChanged(nameof(CurrentSetPasswordLabel));
        OnPropertyChanged(nameof(IsSetPasswordOpen));
    }

    private void NotifySetPasswordChanged()
    {
        OnPropertyChanged(nameof(IsEditedSetLocked));
        OnPropertyChanged(nameof(HasEditedSetPassword));
        OnPropertyChanged(nameof(ShowSetPasswordActions));
        OnPropertyChanged(nameof(ShowCreateSetPassword));
        OnPropertyChanged(nameof(ShowSaveBeforePassword));
        OnPropertyChanged(nameof(SetPasswordState));
        OnPropertyChanged(nameof(SetGroupChoices));
        OnPropertyChanged(nameof(CanEditSet));
    }
}
