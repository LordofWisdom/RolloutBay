using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Desktop.Services;
using RolloutBay.Desktop.ViewModels;
using RolloutBay.Infrastructure.Execution;

namespace RolloutBay.Desktop;

public partial class MainWindow : Window, IDisposable
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    private readonly MainViewModel _viewModel = new();
    private bool _disposed;
    private readonly int _startPage;
    private bool _highContrast;
    private CancellationTokenSource? _backgroundCts;
    private bool _closesForGood;
    private readonly IDisposable _secondStart;

    public MainWindow(int startPage = AppPage.Setup)
    {
        _startPage = startPage;
        // Follow Windows until the settings are loaded, so the first frame already has the right colors.
        _viewModel.UpdateWindowsTheme(ThemeManager.IsWindowsDark());
        ApplyTheme();
        InitializeComponent();
        // The first size must fit a small or strongly scaled screen; the main button is at the bottom of the window.
        Width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        SystemEvents.UserPreferenceChanged += OnWindowsPreferenceChanged;
        DataContext = _viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => ApplyWindowTitleBarTheme();
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(OnTabChanged));
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewMouseDown += (_, _) => _viewModel.RecordUserInteractionForAdminSession();
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        _secondStart = RunningInstance.Listen(Environment.ProcessPath!, () => Dispatcher.InvokeAsync(ShowForSecondStart).Task.Wait(TimeSpan.FromSeconds(9)));
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync().ConfigureAwait(true);
        if (_startPage != AppPage.Setup) _viewModel.SelectedNavIndex = _startPage;
        await _viewModel.LoadUpdatesAsync().ConfigureAwait(true);
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource is TabControl) Dispatcher.BeginInvoke(() => AutomationTree.Refresh(this), DispatcherPriority.ContextIdle);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closesForGood || App.IsSessionEnding) return;

        if (_viewModel.HasUnsavedSet)
        {
            // Saving takes a moment, so the window stays open and is closed again when the question is settled.
            e.Cancel = true;
            Dispatcher.BeginInvoke(async () =>
            {
                if (await _viewModel.ConfirmLeaveSetAsync().ConfigureAwait(true)) Close();
            });
            return;
        }

        if (_viewModel.IsUpdatingSoftware)
        {
            e.Cancel = true;
            // A window cannot be hidden while it handles its own closing.
            Dispatcher.BeginInvoke(ContinueInBackgroundAsync);
            return;
        }

        if (!_viewModel.IsBusy) return;

        var message = _viewModel.IsTurkish
            ? "Şu anda aktif bir kurulum, indirme, dosya okuma veya kaldırma işlemi devam ediyor.\n\nUygulamayı kapatmak işlemi iptal edebilir ve yarım kalmasına yol açabilir. Yine de kapatmak istiyor musunuz?"
            : "An active installation, download, file import, or uninstall operation is currently running.\n\nClosing now will cancel the operation. Do you still want to close?";

        if (_viewModel.IsImportingData)
        {
            message = _viewModel.IsTurkish
                ? "Önceki veriler kopyalanıyor. Şimdi kapatırsanız kopyalama yarım kalır; sonraki açılışta yeniden başlar veya tamamlanır. Eski klasörünüz etkilenmez.\n\nYine de kapatmak istiyor musunuz?"
                : "Earlier data is being copied. If you close now, the copy stops and is repeated or completed on the next start. Your old folder is not affected.\n\nDo you still want to close?";
        }

        var title = _viewModel.IsTurkish ? "Aktif İşlem Devam Ediyor" : "Operation In Progress";
        var result = MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        _viewModel.CancelDeployment();
    }

    /// <summary>
    /// Hides the window until the updates are done. The process stays, because the worker stops after the running app when
    /// nobody listens any more. A click on the notification, on its icon, or a second start shows the window again.
    /// </summary>
    private async Task ContinueInBackgroundAsync()
    {
        if (_backgroundCts is not null) return;
        if (!_viewModel.IsUpdatingSoftware)
        {
            Close(); // They ended in the meantime.
            return;
        }

        using var hidden = _backgroundCts = new CancellationTokenSource();
        using var updatesDone = CancellationTokenSource.CreateLinkedTokenSource(hidden.Token);
        PropertyChangedEventHandler onChanged = (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.IsUpdatingSoftware) && !_viewModel.IsUpdatingSoftware) updatesDone.Cancel();
        };

        _viewModel.PropertyChanged += onChanged;
        try
        {
            Hide();
            var (title, text) = _viewModel.BackgroundUpdateNotice;
            if (await WindowsNotification.ShowAsync(title, text, Timeout.InfiniteTimeSpan, updatesDone.Token).ConfigureAwait(true)) ShowAgain();
            // Without a notification area the updates still have to end before the process does.
            if (!updatesDone.IsCancellationRequested) await Task.Delay(Timeout.InfiniteTimeSpan, updatesDone.Token).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(true);
            if (hidden.IsCancellationRequested) return;

            (title, text) = _viewModel.FinishedUpdateNotice;
            if (await WindowsNotification.ShowAsync(title, text, TimeSpan.FromMinutes(45), hidden.Token).ConfigureAwait(true)) ShowAgain();
            if (hidden.IsCancellationRequested) return;

            _closesForGood = true;
            Close();
        }
        finally
        {
            _viewModel.PropertyChanged -= onChanged;
            _backgroundCts = null;
            if (!_closesForGood && !_disposed && !IsVisible) Show(); // An error must not leave a program that nobody can see.
        }
    }

    private void ShowForSecondStart()
    {
        if (_backgroundCts is { IsCancellationRequested: false }) ShowAgain();
        else if (!_disposed && IsLoaded) BringToFront();
    }

    private void BringToFront()
    {
        if (!IsVisible) Show(); // Not allowed while the window asks whether it may close.
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ShowAgain()
    {
        if (_disposed || _backgroundCts is not { IsCancellationRequested: false } hidden) return;
        _viewModel.SelectedNavIndex = AppPage.Updates;
        BringToFront();
        hidden.Cancel();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        _viewModel.RecordUserInteractionForAdminSession();

        if (e.Key == Key.Escape && _viewModel.IsUnlockModalOpen)
        {
            e.Handled = true;
            UnlockDialog.ClearPassphrases();
            _viewModel.CloseUnlockModalCommand.Execute(null);
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsSetPasswordOpen)
        {
            e.Handled = true;
            _viewModel.CloseSetPasswordCommand.Execute(null);
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !_viewModel.IsUnlockModalOpen && !_viewModel.IsSetPasswordOpen)
        {
            if (FocusActiveScreenSearchBox())
            {
                e.Handled = true;
            }
        }
    }

    private bool FocusActiveScreenSearchBox()
    {
        return _viewModel.SelectedNavIndex switch
        {
            AppPage.Setup => Setup.FocusSearch(),
            AppPage.Sets => Profiles.FocusSearch(),
            AppPage.Software => Catalog.FocusSearch(),
            AppPage.History => History.FocusSearch(),
            _ => false
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(MainViewModel.IsDarkTheme), StringComparison.Ordinal))
        {
            FadeOutOldTheme();
            ApplyTheme();
        }
        else if (string.Equals(e.PropertyName, nameof(MainViewModel.IsUnlockModalOpen), StringComparison.Ordinal)
            && _viewModel.IsUnlockModalOpen)
        {
            Dispatcher.BeginInvoke(UnlockDialog.FocusPassphrase, System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else if (string.Equals(e.PropertyName, nameof(MainViewModel.IsSetPasswordOpen), StringComparison.Ordinal))
        {
            // Passwords never stay in the fields, whichever way the dialog was closed.
            SetPasswordDialog.ClearPasswords();
            if (_viewModel.IsSetPasswordOpen) Dispatcher.BeginInvoke(SetPasswordDialog.FocusFirstField, DispatcherPriority.Loaded);
        }
    }

    // Raised for the light/dark switch, contrast themes and the accent color, on a system thread.
    private void OnWindowsPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _viewModel.UpdateWindowsTheme(ThemeManager.IsWindowsDark());
            if (_highContrast != SystemParameters.HighContrast || _highContrast) ApplyTheme();
        });

    /// <summary>Puts a picture of the window over it and lets it disappear. Without Windows animations the colors change at once.</summary>
    private void FadeOutOldTheme()
    {
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation || _highContrast || Root.ActualWidth < 1 || Root.ActualHeight < 1) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var picture = new RenderTargetBitmap(
            (int)Math.Ceiling(Root.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(Root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        ThemeFade.BeginAnimation(OpacityProperty, null);
        ThemeFade.Visibility = Visibility.Collapsed;
        picture.Render(Root);
        ThemeFade.Source = picture;
        ThemeFade.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        fade.Completed += (_, _) =>
        {
            if (!ReferenceEquals(ThemeFade.Source, picture)) return;
            ThemeFade.Visibility = Visibility.Collapsed;
            ThemeFade.Source = null;
        };
        ThemeFade.BeginAnimation(OpacityProperty, fade);
    }

    private void ApplyTheme()
    {
        _highContrast = SystemParameters.HighContrast;
        ThemeManager.ApplyTheme(System.Windows.Application.Current.Resources, _viewModel.IsDarkTheme, _highContrast);
        ApplyWindowTitleBarTheme();
    }

    private void ApplyWindowTitleBarTheme()
    {
        if (!OperatingSystem.IsWindows()) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var value = _viewModel.IsDarkTheme && !_highContrast ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    private void OnWindowClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;

        SystemEvents.UserPreferenceChanged -= OnWindowsPreferenceChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.CloseRequested -= OnCloseRequested;
        _secondStart.Dispose();
        _viewModel.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
}
