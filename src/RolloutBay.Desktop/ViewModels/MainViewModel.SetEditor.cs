using System.Windows;
using RolloutBay.Application.Setup;
using RolloutBay.Domain.Models;

namespace RolloutBay.Desktop.ViewModels;

/// <summary>The right side of the "Sets" page: one set, its picture, its texts and its apps.</summary>
public sealed partial class MainViewModel
{
    private static readonly DepartmentProfile EmptySet = new();

    // Null until a set is shown: if the saved data cannot be read, there is nothing that could be unsaved.
    private SetDraft? _loadedSet;
    private bool _isSetShownInTurkish = true;
    private bool _isLoadingSet;
    private string _editProfileIcon = string.Empty;

    /// <summary>Set by the list. Leaving a set with unsaved edits asks first.</summary>
    public DepartmentProfileViewModel? SelectedProfileForEdit
    {
        get => _selectedProfileForEdit;
        set
        {
            // The list reports null whenever a search hides the selected row; that is not a choice.
            if (value is null || ReferenceEquals(value, _selectedProfileForEdit)) return;
            if (!HasUnsavedSet)
            {
                ShowSet(value);
                return;
            }

            LeaveSetThen(() => ShowSet(value), nameof(SelectedProfileForEdit));
        }
    }

    public bool IsNewSet => SelectedProfileForEdit is null;
    public bool IsExistingSet => !IsNewSet;
    public bool HasUnsavedSet => !_isLoadingSet && _loadedSet is not null && !CurrentDraft().IsSameAs(_loadedSet);

    /// <summary>False until a set is shown: text typed before that would disappear without a question.</summary>
    public bool CanEditSet => _loadedSet is not null && !IsEditedSetLocked;

    /// <summary>Actions on the stored set are offered only while the editor shows exactly that set.</summary>
    public bool ShowSetActions => IsExistingSet && !HasUnsavedSet;
    public string SetEditorTitle => !string.IsNullOrWhiteSpace(EditProfileName) ? EditProfileName.Trim() : L["Sets.NewTitle"];
    public string SetStateText => HasUnsavedSet ? L["Sets.Unsaved"] : string.Empty;

    public string EditProfileName { get => _editProfileName; set => EditSet(ref _editProfileName, value, nameof(EditProfileName)); }
    public string EditProfileCategory { get => _editProfileCategory; set => EditSet(ref _editProfileCategory, value, nameof(EditProfileCategory)); }
    public string EditProfileDescription { get => _editProfileDescription; set => EditSet(ref _editProfileDescription, value, nameof(EditProfileDescription)); }
    public string EditProfileWorkflowNotes { get => _editProfileWorkflowNotes; set => EditSet(ref _editProfileWorkflowNotes, value, nameof(EditProfileWorkflowNotes)); }
    public bool EditProfileVisibleInLockedMode { get => _editProfileVisibleInLockedMode; set => EditSet(ref _editProfileVisibleInLockedMode, value, nameof(EditProfileVisibleInLockedMode)); }

    public IReadOnlyList<SetIconViewModel> SetIconChoices => SetIconViewModel.All(IsTurkish);

    /// <summary>The picture that is shown: the chosen one, or the one that follows from the name.</summary>
    public SetIconViewModel? EditSetIcon
    {
        get => SetIconViewModel.For(_editProfileIcon, EditProfileName, EditProfileCategory, IsTurkish);
        set
        {
            if (value is null || value.Key == EditSetIcon?.Key) return;
            EditSet(ref _editProfileIcon, value.Key, nameof(EditSetIcon));
        }
    }

    public bool IsSetIconAutomatic => _editProfileIcon.Length == 0;

    private void EditSet<T>(ref T field, T value, string property)
    {
        if (SetProperty(ref field, value, property)) OnSetEdited();
    }

    private void OnSetEdited()
    {
        if (_isLoadingSet) return;
        OnPropertyChanged(nameof(CanEditSet));
        OnPropertyChanged(nameof(HasUnsavedSet));
        OnPropertyChanged(nameof(ShowSetActions));
        OnPropertyChanged(nameof(SetEditorTitle));
        OnPropertyChanged(nameof(SetStateText));
        OnPropertyChanged(nameof(EditSetIcon));
        OnPropertyChanged(nameof(IsSetIconAutomatic));
        OnPropertyChanged(nameof(ProfileSelectedPackageCountText));
        SaveProfileCommand.RaiseCanExecuteChanged();
        NotifySetPasswordChanged();
    }

    private SetDraft CurrentDraft() => new(
        EditProfileName, EditProfileDescription, EditProfileCategory, EditProfileWorkflowNotes, EditProfileVisibleInLockedMode, _editProfileIcon,
        ProfilePackageToggles.Where(t => t.IsIncluded).Select(t => t.PackageId).ToList());

    private bool CanSaveSet() => !IsBusy && HasUnsavedSet && !string.IsNullOrWhiteSpace(EditProfileName);

    /// <summary>Shows a set, or an empty form for a new one. Edits of the set shown before are dropped.</summary>
    private void ShowSet(DepartmentProfileViewModel? set)
    {
        _selectedProfileForEdit = set;
        LoadProfileIntoEditor(set);
        OnPropertyChanged(nameof(SelectedProfileForEdit));
        OnPropertyChanged(nameof(IsNewSet));
        OnPropertyChanged(nameof(IsExistingSet));
        NotifySetPasswordChanged();
        DuplicateProfileCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
    }

    /// <summary>The list of apps changed. Edits that are not saved yet stay in the form.</summary>
    private void RefreshSetEditor()
    {
        if (!HasUnsavedSet)
        {
            LoadProfileIntoEditor(SelectedProfileForEdit);
            return;
        }

        var edited = CurrentDraft();
        LoadProfileIntoEditor(SelectedProfileForEdit, _isSetShownInTurkish);
        EditProfileName = edited.Name;
        EditProfileDescription = edited.Description;
        EditProfileCategory = edited.Category;
        EditProfileWorkflowNotes = edited.Notes;
        EditProfileVisibleInLockedMode = edited.VisibleInLockedMode;
        _editProfileIcon = edited.Icon;
        var ticked = edited.PackageIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var toggle in ProfilePackageToggles) toggle.IsIncluded = ticked.Contains(toggle.PackageId);
        OnSetEdited();
    }

    private void LoadProfileIntoEditor(DepartmentProfileViewModel? profile, bool? turkish = null)
    {
        var set = profile?.Model ?? EmptySet;
        _isLoadingSet = true;
        try
        {
            _isSetShownInTurkish = turkish ?? IsTurkish;
            var draft = SetDraft.Of(set, _isSetShownInTurkish);
            EditProfileName = draft.Name;
            EditProfileDescription = draft.Description;
            EditProfileCategory = draft.Category;
            EditProfileWorkflowNotes = draft.Notes;
            EditProfileVisibleInLockedMode = draft.VisibleInLockedMode;
            _editProfileIcon = draft.Icon;

            // The apps of the set come first; the order stays while boxes are ticked, so nothing jumps under the mouse.
            var included = draft.PackageIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            ProfilePackageToggles.Clear();
            foreach (var app in AllPackages.OrderByDescending(p => included.Contains(p.Id)).ThenBy(p => p.DisplayName, TurkishComparer))
            {
                var toggle = new ProfilePackageToggleItem(app, included.Contains(app.Id));
                toggle.PropertyChanged += (_, _) => OnSetEdited();
                ProfilePackageToggles.Add(toggle);
            }

            _profilePackageSearchQuery = string.Empty;
            OnPropertyChanged(nameof(ProfilePackageSearchQuery));
            ApplyProfilePackageToggleFilter();
            _loadedSet = CurrentDraft();
        }
        finally
        {
            _isLoadingSet = false;
        }

        OnSetEdited();
    }

    private void StartNewProfile()
    {
        if (!EnsureAdminUnlockedForMutation("Yeni Paket Oluşturma")) return;
        if (HasUnsavedSet) LeaveSetThen(() => ShowSet(null), nameof(SelectedProfileForEdit));
        else ShowSet(null);
        NewSetStarted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The view puts the cursor into the name field.</summary>
    public event EventHandler? NewSetStarted;

    /// <summary>Undoes what the control already shows, asks, and goes on when the edits are saved or given up.</summary>
    private void LeaveSetThen(Action goOn, string propertyToRestore) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(async () =>
        {
            OnPropertyChanged(propertyToRestore);
            if (await ConfirmLeaveSetAsync().ConfigureAwait(true)) goOn();
        });

    /// <summary>False when the user wants to go on editing, or when the set cannot be saved yet.</summary>
    public async Task<bool> ConfirmLeaveSetAsync()
    {
        if (!HasUnsavedSet) return true;
        var (set, lockState) = (SelectedProfileForEdit, AdminLockState);
        var answer = MessageBox.Show(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, L["Sets.LeaveQuestion"], SetEditorTitle),
            "RolloutBay", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        // The idle lock may have replaced the sets while the question was open.
        if (answer == MessageBoxResult.Cancel || lockState != AdminLockState || !ReferenceEquals(set, SelectedProfileForEdit)) return false;
        if (answer == MessageBoxResult.No)
        {
            LoadProfileIntoEditor(SelectedProfileForEdit);
            return true;
        }

        if (TellIfBusy()) return false;
        if (!CanSaveSet())
        {
            ShowToast(L["Sets.NameMissingTitle"], L["Sets.NameMissing"], isError: true);
            return false;
        }

        try
        {
            await SaveProfileAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            HandleUnexpectedCommandException(ex);
            return false;
        }

        return !HasUnsavedSet;
    }

    private async Task SaveProfileAsync()
    {
        if (!EnsureAdminUnlockedForMutation("Paket Kaydetme")) return;
        var existing = SelectedProfileForEdit;
        var previous = existing?.Model;
        var updated = CurrentDraft().ApplyTo(previous ?? new DepartmentProfile { Id = NewSetId() }, _isSetShownInTurkish);
        if (existing is not null)
        {
            existing.Model = updated;
        }
        else
        {
            existing = new DepartmentProfileViewModel(updated);
            existing.SetCulture(IsTurkish);
            AllProfiles.Add(existing);
        }

        try
        {
            await PersistAllProtectedOrPlaintextAsync(saveCatalog: false, saveProfiles: true, saveSettings: false).ConfigureAwait(true);
        }
        catch
        {
            // Not written, so the list must not show it as saved; the form keeps the edits for another try.
            if (previous is null) AllProfiles.Remove(existing);
            else existing.Model = previous;
            throw;
        }

        RefreshProfileSummaries();
        ApplyProfileFilter();
        ApplyDashboardProfileFilter();
        ShowSet(existing);
        var count = updated.PackageIds.Count;
        var msg = IsTurkish ? $"'{existing.DisplayName}' kaydedildi ({count} yazılım)." : $"'{existing.DisplayName}' saved ({count} apps).";
        StatusBannerText = msg;
        ShowToast(IsTurkish ? "Paket kaydedildi" : "Set saved", msg, isError: false);
        AppendUiLog("Bilgi", "ProfilKaydet", "-", msg);
    }

    /// <summary>Not a time of day: two sets made at the same second of different days would overwrite each other.</summary>
    private static string NewSetId() => $"set-{Guid.NewGuid():N}"[..16];
}
