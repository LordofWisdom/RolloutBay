using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Environment;

namespace RolloutBay.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // Read before this window loads its first icon, which leaves the same trace.
    private readonly bool _wasUsedPortably;
    private bool _isImportingData;
    private bool _isReadingInstallers;

    public bool IsImportingData
    {
        get => _isImportingData;
        private set
        {
            if (SetProperty(ref _isImportingData, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                RefreshCommandStates();
            }
        }
    }

    /// <summary>
    /// On the first run of an installed copy, offers to copy the data of an earlier portable copy, and completes a copy that
    /// was interrupted. Returns false when the application must close instead of starting with incomplete data.
    /// </summary>
    private async Task<bool> PrepareInstalledDataAsync()
    {
        if (!_folders.IsInstalled
            || (!_folders.CanImport && !PortableDataImport.HasUnfinishedCopy(_folders) && !PortableDataImport.HasStaging(_folders)))
        {
            return true;
        }

        IsImportingData = true;
        try
        {
            // Let the main window draw itself first; otherwise a question appears over an empty window.
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            using var importLock = PortableDataImport.TryLock(_folders);
            if (importLock is null)
            {
                Ask(
                    IsTurkish
                        ? $"RolloutBay başka bir pencerede ilk açılış ayarlarını yapıyor veya veri klasörüne yazılamıyor. Önce diğer pencereyi tamamlayın.\n\nVeri klasörü: {_folders.DataRoot}"
                        : $"RolloutBay is being set up in another window, or its data folder cannot be written. Finish the other window first.\n\nData folder: {_folders.DataRoot}",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return false;
            }

            // Left behind by a copy that was closed early. If it cannot be removed now, the next start tries again.
            await RunImportStepAsync(() => Task.Run(() => PortableDataImport.DiscardStaging(_folders))).ConfigureAwait(true);
            if (!PortableDataImport.HasUnfinishedCopy(_folders) && !_folders.CanImport)
            {
                return true;
            }

            return await OfferPortableDataImportAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Continuing would skip the Admin Lock check and show an unlocked window.
            Ask((IsTurkish ? "RolloutBay açılamadı: " : "RolloutBay could not start: ") + LocalizeErrorText(ex.Message), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            IsImportingData = false;
            StatusBannerText = _localization.GetString("Status.Ready");
        }
    }

    private async Task<bool> OfferPortableDataImportAsync()
    {
        string? failure = null;
        while (true)
        {
            if (PortableDataImport.HasUnfinishedCopy(_folders))
            {
                failure = await RunImportStepAsync(() => PortableDataImport.FinishAsync(_folders)).ConfigureAwait(true);
                if (failure is null)
                {
                    return true;
                }

                if (Ask(
                    failure + (IsTurkish
                        ? "\n\nVeri kopyalama tamamlanamadı. Yeniden denemek ister misiniz? Hayır derseniz RolloutBay kapanır ve sonraki açılışta kaldığı yerden sürer."
                        : "\n\nThe data copy could not be completed. Do you want to try again? If you choose No, RolloutBay closes and continues on the next start."),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return false;
                }

                continue;
            }

            var prefix = failure is null ? string.Empty : failure + "\n\n";
            var image = failure is null ? MessageBoxImage.Question : MessageBoxImage.Warning;
            string folder;
            if (_folders.IsProgramFolderLocked)
            {
                // Starting without the lock would drop a protection that an administrator set up.
                if (Ask(
                    prefix + (IsTurkish
                        ? "Program klasöründe Yönetici Kilidi ile korunan bir RolloutBay yapılandırması var. Devam etmek için bu veriler kullanıcı klasörünüze kopyalanacak; kilit geçerli kalır.\n\nİptal ederseniz RolloutBay kapanır."
                        : "The program folder contains a RolloutBay configuration protected by Admin Lock. To continue, this data is copied to your user folder; the lock stays in effect.\n\nIf you cancel, RolloutBay closes."),
                    MessageBoxButton.OKCancel,
                    image) != MessageBoxResult.OK)
                {
                    return false;
                }

                folder = _folders.ProgramRoot;
            }
            else if (_folders.HasDataInProgramFolder)
            {
                if (Ask(
                    prefix + (IsTurkish
                        ? "Program klasöründe önceki RolloutBay verileri bulundu. Kullanıcı klasörünüze kopyalansın mı? Eski dosyalar değiştirilmez ve silinmez.\n\nHayır derseniz RolloutBay boş ayarlarla açılır."
                        : "Earlier RolloutBay data was found in the program folder. Copy it to your user folder? The old files are not changed or deleted.\n\nIf you choose No, RolloutBay starts with empty settings."),
                    MessageBoxButton.YesNo,
                    image) != MessageBoxResult.Yes)
                {
                    return true;
                }

                folder = _folders.ProgramRoot;
            }
            else if (failure is null && !_wasUsedPortably)
            {
                return true;
            }
            else
            {
                if (Ask(
                    prefix + (IsTurkish
                        ? "RolloutBay'i daha önce taşınabilir olarak kullandınız mı?\n\nEvet derseniz eski RolloutBay klasörünü seçersiniz. Ayarlar, katalog, kurulum dosyaları, günlükler ve raporlar kullanıcı klasörünüze kopyalanır. Eski klasör değiştirilmez ve silinmez.\n\nHayır derseniz RolloutBay boş ayarlarla açılır ve bu soru yeniden sorulmaz."
                        : "Have you used RolloutBay as a portable copy before?\n\nIf you choose Yes, you select the old RolloutBay folder. Settings, catalog, installers, logs and reports are copied to your user folder. The old folder is not changed or deleted.\n\nIf you choose No, RolloutBay starts with empty settings and does not ask again."),
                    MessageBoxButton.YesNo,
                    image) != MessageBoxResult.Yes)
                {
                    return true;
                }

                var dialog = new OpenFolderDialog
                {
                    Title = IsTurkish ? "Eski RolloutBay Klasörünü Seçin" : "Select the Old RolloutBay Folder"
                };
                if (dialog.ShowDialog(System.Windows.Application.Current.MainWindow) != true)
                {
                    failure = null;
                    continue;
                }

                folder = dialog.FolderName;
            }

            failure = await ImportPortableDataAsync(folder).ConfigureAwait(true);
            if (failure is null)
            {
                return true;
            }
        }
    }

    /// <summary>Returns the reason to show to the user when the data was not copied.</summary>
    private async Task<string?> ImportPortableDataAsync(string folder)
    {
        var problem = PortableDataProblem.None;
        PortableDataImportResult? result = null;
        var failure = await RunImportStepAsync(async () =>
        {
            problem = await Task.Run(() => PortableDataImport.Check(folder, _folders)).ConfigureAwait(true);
            if (problem == PortableDataProblem.None)
            {
                result = await PortableDataImport.CopyAsync(folder, _folders).ConfigureAwait(true);
            }
        }).ConfigureAwait(true);

        if (failure is not null)
        {
            return failure;
        }

        if (result is null)
        {
            return problem == PortableDataProblem.OverlapsNewFolder
                ? (IsTurkish
                    ? "Seçilen klasör yeni veri klasörünü içeriyor veya onun içinde."
                    : "The selected folder contains the new data folder or is inside it.")
                : (IsTurkish
                    ? "Seçilen klasörde RolloutBay verisi bulunamadı. İçinde 'catalog' veya 'config' klasörü bulunan RolloutBay klasörünü seçin."
                    : "The selected folder contains no RolloutBay data. Select the RolloutBay folder that contains the 'catalog' or 'config' folder.");
        }

        var notes = new List<string>();
        if (result.KeptExisting > 0)
        {
            notes.Add(IsTurkish ? $"{result.KeptExisting} mevcut dosya korundu." : $"{result.KeptExisting} existing files were kept.");
        }

        if (result.SkippedLinks > 0)
        {
            notes.Add(IsTurkish ? $"{result.SkippedLinks} klasör bağlantısı kopyalanmadı." : $"{result.SkippedLinks} folder links were not copied.");
        }

        if (result.MissingFolders.Count > 0)
        {
            notes.Add((IsTurkish ? "Ayarlarda geçen şu klasörler bulunamadı: " : "These folders in the settings were not found: ")
                + string.Join(", ", result.MissingFolders));
        }

        AppendUiLog(notes.Count > 0 ? "Uyarı" : "Bilgi", "VeriKopyalama", "-", string.Join(" ", [$"{result.CopiedFiles} dosya kopyalandı.", .. notes]));
        ShowToast(
            IsTurkish ? "Veriler Kopyalandı" : "Data Copied",
            string.Join(" ", [IsTurkish
                ? $"{result.CopiedFiles} dosya kopyalandı. Eski klasör değiştirilmedi."
                : $"{result.CopiedFiles} files were copied. The old folder was not changed.", .. notes]));
        return null;
    }

    private async Task<string?> RunImportStepAsync(Func<Task> step)
    {
        StatusBannerText = IsTurkish
            ? "Önceki veriler kopyalanıyor; kurulum dosyaları büyükse birkaç dakika sürebilir..."
            : "Copying earlier data; this can take a few minutes if the installers are large...";
        try
        {
            await step().ConfigureAwait(true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or SecurityException)
        {
            AppendUiLog("Hata", "VeriKopyalama", "-", ex.Message);
            return (IsTurkish ? "Veriler kopyalanamadı: " : "The data could not be copied: ") + LocalizeErrorText(ex.Message);
        }
    }

    private MessageBoxResult Ask(string text, MessageBoxButton buttons, MessageBoxImage image) => MessageBox.Show(
        System.Windows.Application.Current.MainWindow,
        text,
        IsTurkish ? "Önceki RolloutBay Verileri" : "Earlier RolloutBay Data",
        buttons,
        image,
        buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.OK);

    private void ForgetImportedPaths(AdminVaultPayload saved)
    {
        try
        {
            PortableDataImport.ForgetPathMap(_folders, saved.ProtectedSettingsJson, saved.SoftwareCatalog);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendUiLog("Uyarı", "VeriKopyalama", "-", $"Eski klasör eşlemesi silinemedi: {ex.Message}");
        }
    }

    private bool _oldPathsReported;

    /// <summary>The folder map of an earlier version is not trusted, so only an administrator can renew the signed paths.</summary>
    private void ReportOldImportedPaths(string settingsJson, SoftwareCatalog catalog)
    {
        if (_oldPathsReported || !PortableDataImport.NeedsUntrustedPathMap(settingsJson, catalog, _folders)) return;

        _oldPathsReported = true;
        ShowToast(L["Lock.OldPathsTitle"], L["Lock.OldPathsMessage"], isError: true);
        AppendUiLog("Uyarı", "VeriKopyalama", "-", L["Lock.OldPathsMessage"]);
    }

    private string MapImportedPaths(string settingsJson) => PortableDataImport.MapPaths(settingsJson, _folders);

    private SoftwareCatalog MapImportedPaths(SoftwareCatalog catalog) => PortableDataImport.MapPaths(catalog, _folders);
}
