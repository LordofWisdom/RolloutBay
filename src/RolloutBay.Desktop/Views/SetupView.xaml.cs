using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Desktop.ViewModels;

namespace RolloutBay.Desktop.Views;

public partial class SetupView : UserControl
{
    private MainViewModel? _viewModel;
    private SetupRowViewModel? _shownRow;

    public SetupView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SearchBox.TextChanged += (_, _) => Dispatcher.BeginInvoke(() => AutomationTree.Refresh(this), DispatcherPriority.ContextIdle);
    }

    public bool FocusSearch() => SearchBox.IsVisible && SearchBox.Focus();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel is not null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SetupStep):
                Dispatcher.BeginInvoke(OnStepChanged, DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.SetupProgress):
                Dispatcher.BeginInvoke(ShowWorkingRow, DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.IsStopQuestionOpen):
                Dispatcher.BeginInvoke(OnStopQuestionChanged, DispatcherPriority.Loaded);
                break;
        }
    }

    /// <summary>
    /// The button that led here is often gone in the next step. The focus then goes to the title: a screen reader
    /// reads the new step, and a second press of Enter does not start anything by accident.
    /// </summary>
    private void OnStepChanged()
    {
        if (!IsVisible) return;
        PageScroll.ScrollToTop();
        _shownRow = null;
        if (IsKeyboardFocusWithin || Keyboard.FocusedElement is null or Window) TitleText.Focus();
        Announce(TitleText);
        Announce(DetailText);
    }

    /// <summary>The pressed button disappears with its row; the next one takes over the focus, so a list can be shortened by keyboard.</summary>
    private void OnRemoveRowClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not FrameworkElement { DataContext: SetupRowViewModel row }) return;
        var index = _viewModel.SetupRows.IndexOf(row);
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible || _viewModel.SetupRows.Contains(row)) return;
            var next = Enumerable.Range(0, _viewModel.SetupRows.Count)
                .OrderBy(i => Math.Abs(i - index))
                .Select(i => FindRemoveButton(Rows.ItemContainerGenerator.ContainerFromIndex(i)))
                .FirstOrDefault(b => b is not null);
            if (next?.Focus() != true && !EditListButton.Focus()) TitleText.Focus();
        }, DispatcherPriority.Loaded);
    }

    private static Button? FindRemoveButton(DependencyObject? parent)
    {
        if (parent is null) return null;
        if (parent is Button { IsVisible: true } button) return button;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            if (FindRemoveButton(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        }

        return null;
    }

    private void OnStopQuestionChanged()
    {
        if (IsVisible && _viewModel is { IsStopQuestionOpen: true }) KeepInstallingButton.Focus();
    }

    /// <summary>Keeps the app that is being installed in sight in long lists, once per app.</summary>
    private void ShowWorkingRow()
    {
        if (!IsVisible || _viewModel is null) return;
        var row = _viewModel.SetupRows.FirstOrDefault(r => r.IsWorking);
        if (row is null || ReferenceEquals(row, _shownRow)) return;
        _shownRow = row;
        if (Rows.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container) container.BringIntoView();
    }

    private static void Announce(UIElement element)
    {
        if (!AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
