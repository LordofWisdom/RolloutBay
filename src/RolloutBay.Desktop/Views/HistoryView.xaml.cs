using System.Windows.Controls;

namespace RolloutBay.Desktop.Views;

public partial class HistoryView : UserControl
{
    public HistoryView() => InitializeComponent();

    public bool FocusSearch() => Logs.IsVisible && Logs.FocusSearch();
}
