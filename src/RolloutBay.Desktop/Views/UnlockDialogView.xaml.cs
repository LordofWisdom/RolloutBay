using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RolloutBay.Desktop.ViewModels;

namespace RolloutBay.Desktop.Views;

public partial class UnlockDialogView : UserControl
{
    public UnlockDialogView() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    public void FocusPassphrase() => UnlockAdminPassphraseBox.Focus();

    public void ClearPassphrases()
    {
        UnlockAdminPassphraseBox.Clear();
        RecoveryNewPassphraseBox.Clear();
        RecoveryConfirmPassphraseBox.Clear();
    }

    private void OnRecoveryNewPassphraseChanged(object sender, RoutedEventArgs e) =>
        ViewModel.UpdatePassphraseStrengthPreview(RecoveryNewPassphraseBox.Password);

    private async void OnUnlockAdminClick(object sender, RoutedEventArgs e)
    {
        var pass = UnlockAdminPassphraseBox.Password;
        try
        {
            await ViewModel.UnlockAdminWithPassphraseAsync(pass).ConfigureAwait(true);
        }
        finally
        {
            UnlockAdminPassphraseBox.Clear();
        }
    }

    private void OnUnlockPassphraseKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnUnlockAdminClick(sender, e);
        }
    }

    private async void OnRecoverAdminClick(object sender, RoutedEventArgs e)
    {
        var newPass = RecoveryNewPassphraseBox.Password;
        var confirm = RecoveryConfirmPassphraseBox.Password;
        try
        {
            var ok = await ViewModel.RecoverAdminWithKeyAsync(newPass, confirm).ConfigureAwait(true);
            if (ok)
            {
                RecoveryNewPassphraseBox.Clear();
                RecoveryConfirmPassphraseBox.Clear();
            }
        }
        finally
        {
            RecoveryNewPassphraseBox.Clear();
            RecoveryConfirmPassphraseBox.Clear();
        }
    }
}
