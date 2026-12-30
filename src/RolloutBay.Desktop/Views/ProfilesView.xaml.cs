using System.Windows.Controls;
using RolloutBay.Desktop.ViewModels;

namespace RolloutBay.Desktop.Views;

public partial class ProfilesView : UserControl
{
    public ProfilesView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel old) old.NewSetStarted -= OnNewSetStarted;
            if (e.NewValue is MainViewModel current) current.NewSetStarted += OnNewSetStarted;
        };
    }

    private void OnNewSetStarted(object? sender, EventArgs e)
    {
        EditorTabs.SelectedIndex = 0;
        NameBox.Focus();
    }

    public bool FocusSearch() => ProfileSearchBox.Focus();
}
