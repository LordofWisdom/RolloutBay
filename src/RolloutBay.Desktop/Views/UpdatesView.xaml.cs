using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Threading;
using RolloutBay.Desktop.ViewModels;

namespace RolloutBay.Desktop.Views;

public partial class UpdatesView : UserControl
{
    public UpdatesView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel previous) previous.UpdateGroups.CollectionChanged -= OnGroupsChanged;
            if (e.NewValue is MainViewModel current) current.UpdateGroups.CollectionChanged += OnGroupsChanged;
        };
    }

    /// <summary>A new grouping starts with the most urgent updates; WPF would keep the old position and hide them above the edge.</summary>
    private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset) Dispatcher.InvokeAsync(UpdateList.ScrollToTop, DispatcherPriority.Background);
    }
}
