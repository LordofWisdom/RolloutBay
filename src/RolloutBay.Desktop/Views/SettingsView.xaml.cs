using System.Windows;
using System.Windows.Controls;
using RolloutBay.Desktop.ViewModels;

namespace RolloutBay.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    private void OnSetupAdminPassphraseChanged(object sender, RoutedEventArgs e) =>
        ViewModel.UpdatePassphraseStrengthPreview(SetupAdminPassphraseBox.Password);

    private void OnNewAdminPassphraseChanged(object sender, RoutedEventArgs e) =>
        ViewModel.UpdatePassphraseStrengthPreview(NewAdminPassphraseBox.Password);

    private async void OnEnableAdminLockClick(object sender, RoutedEventArgs e)
    {
        var pass = SetupAdminPassphraseBox.Password;
        var confirm = SetupAdminConfirmBox.Password;
        try
        {
            var ok = await ViewModel.EnableAdminLockAsync(pass, confirm).ConfigureAwait(true);
            if (ok)
            {
                SetupAdminPassphraseBox.Clear();
                SetupAdminConfirmBox.Clear();
            }
        }
        finally
        {
            if (pass.Length > 0 && confirm.Length > 0 && ViewModel.IsAdminLockEnabled)
            {
                SetupAdminPassphraseBox.Clear();
                SetupAdminConfirmBox.Clear();
            }
        }
    }

    private async void OnChangeAdminPassphraseClick(object sender, RoutedEventArgs e)
    {
        var current = CurrentAdminPassphraseBox.Password;
        var next = NewAdminPassphraseBox.Password;
        var confirm = ConfirmNewAdminPassphraseBox.Password;
        try
        {
            await ViewModel.ChangeAdminPassphraseAsync(current, next, confirm).ConfigureAwait(true);
        }
        finally
        {
            CurrentAdminPassphraseBox.Clear();
            NewAdminPassphraseBox.Clear();
            ConfirmNewAdminPassphraseBox.Clear();
        }
    }

    private async void OnDisableAdminLockClick(object sender, RoutedEventArgs e)
    {
        var current = CurrentAdminPassphraseBox.Password;
        try
        {
            await ViewModel.DisableAdminLockAsync(current).ConfigureAwait(true);
        }
        finally
        {
            CurrentAdminPassphraseBox.Clear();
            NewAdminPassphraseBox.Clear();
            ConfirmNewAdminPassphraseBox.Clear();
        }
    }
}
