using System.Windows;
using System.Windows.Controls;
using RolloutBay.Desktop.ViewModels;

namespace RolloutBay.Desktop.Views;

public partial class CatalogView : UserControl
{
    public CatalogView() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    public bool FocusSearch() => ViewModel.SelectedCatalogTabIndex switch
    {
        0 => CatalogSearchBox.Focus(),
        2 => OnlineSearchBox.Focus(),
        _ => false
    };

    /// <summary>A typed password must not wait in a page that was left or locked.</summary>
    private void OnNasPasswordVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) NasPasswordBox.Clear();
    }

    private async void OnTestNasClick(object sender, RoutedEventArgs e)
    {
        var transientPassword = NasPasswordBox.Password;
        try
        {
            await ViewModel.TestAndScanNasAsync(transientPassword).ConfigureAwait(true);
        }
        finally
        {
            NasPasswordBox.Clear();
        }
    }
}
