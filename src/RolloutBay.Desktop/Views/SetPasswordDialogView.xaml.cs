using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RolloutBay.Desktop.ViewModels;

namespace RolloutBay.Desktop.Views;

public partial class SetPasswordDialogView : UserControl
{
    public SetPasswordDialogView() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    public void FocusFirstField() => (ViewModel.AsksCurrentSetPassword ? CurrentBox : NewBox).Focus();

    public void ClearPasswords()
    {
        CurrentBox.Clear();
        NewBox.Clear();
        RepeatBox.Clear();
    }

    private async void OnSubmit(object sender, RoutedEventArgs e)
    {
        var (current, wanted, repeated) = (CurrentBox.Password, NewBox.Password, RepeatBox.Password);
        await ViewModel.SubmitSetPasswordAsync(current, wanted, repeated).ConfigureAwait(true);
        if (!ViewModel.IsSetPasswordOpen || ViewModel.HasSetPasswordError)
        {
            CurrentBox.Clear();
            if (ViewModel.IsSetPasswordOpen) FocusFirstField();
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnSubmit(sender, e);
    }
}
