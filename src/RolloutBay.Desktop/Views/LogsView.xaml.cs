using System.Windows.Controls;

namespace RolloutBay.Desktop.Views;

public partial class LogsView : UserControl
{
    public LogsView() => InitializeComponent();

    public bool FocusSearch() => LogSearchBox.Focus();
}
