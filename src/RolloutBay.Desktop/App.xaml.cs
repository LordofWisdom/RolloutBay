using System.IO;
using System.Windows;
using System.Windows.Threading;
using RolloutBay.Application.Appearance;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Updates;
using RolloutBay.Desktop.Services;
using RolloutBay.Desktop.ViewModels;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Desktop;

public partial class App : System.Windows.Application
{
    /// <summary>Windows is signing out or shutting down: nothing can go on in the background.</summary>
    internal static bool IsSessionEnding { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        _ = DllHardening.Apply();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);
        SessionEnding += (_, _) => IsSessionEnding = true;

        if (e.Args is [UpdateTasks.ReminderArgument])
        {
            if (RunningInstance.Exists(Environment.ProcessPath!))
            {
                Shutdown(); // The open window shows new versions itself, and it may be installing them right now.
                return;
            }

            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RemindOfUpdatesAsync();
            return;
        }

        // Also when its window was closed: updates may still be running behind it.
        using var claim = RunningInstance.TryClaim(Environment.ProcessPath!);
        if (claim is null && RunningInstance.TryShow(Environment.ProcessPath!))
        {
            Shutdown();
            return;
        }

        new MainWindow().Show(); // From here on the window holds the name.
    }

    /// <summary>Started by the Windows Task Scheduler. There is no window unless the user clicks the notification.</summary>
    private async Task RemindOfUpdatesAsync()
    {
        try
        {
            var folders = AppFolders.Locate();
            var instruction = UpdateInstruction.Effective(
                UpdateInstructionStore.Load(folders.ResolveData(MainViewModel.UpdateInstructionFile)),
                AutomaticUpdateService.LoadInstruction());
            var (installed, open) = await Task.Run(() => UpdateReminder.RunAsync(
                instruction,
                UpdateScanner.CreateDefault(),
                new WinGetUpdater(new ProcessJobRunner(), WinGetLocator.FindProtectedExecutable(), onlyForEveryone: false),
                Path.GetDirectoryName(folders.ResolveData(MainViewModel.UpdateInstructionFile)))).ConfigureAwait(true);

            var localization = new LocalizationService();
            localization.SetCulture(AppearanceStore.Load(folders.ResolveData(MainViewModel.AppearanceFile))?.Language ?? LocalizationService.LanguageFor(System.Globalization.CultureInfo.CurrentUICulture));
            if (new UpdateTexts(localization).Notification(installed, open) is { } notice
                && await WindowsNotification.ShowAsync(notice.Title, notice.Text, TimeSpan.FromMinutes(45)).ConfigureAwait(true))
            {
                if (RunningInstance.TryShow(Environment.ProcessPath!))
                {
                    Shutdown();
                    return;
                }

                ShutdownMode = ShutdownMode.OnLastWindowClose;
                new MainWindow(startPage: AppPage.Updates).Show();
                return;
            }
        }
        catch (Exception ex)
        {
            // Nobody is waiting for this process, so an error must neither open a message box nor keep it alive.
            _ = WriteMaskedCrashDump("UpdateReminder", ex);
        }

        Shutdown();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = WriteMaskedCrashDump("DispatcherUnhandledException", e.Exception);
        e.Handled = true;

        var localization = new LocalizationService();
        localization.SetCulture((Current.MainWindow?.DataContext as MainViewModel)?.IsTurkish == false ? "en-US" : "tr-TR");
        var notice = string.Format(System.Globalization.CultureInfo.InvariantCulture, localization.GetString("Error.Unexpected"), SecretRedactor.Redact(e.Exception.Message));
        if (!string.IsNullOrWhiteSpace(logPath)) notice += "\n\n" + string.Format(System.Globalization.CultureInfo.InvariantCulture, localization.GetString("Error.Unexpected.Log"), logPath);

        MessageBox.Show(
            notice,
            "RolloutBay",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _ = WriteMaskedCrashDump("AppDomainUnhandledException", ex);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _ = WriteMaskedCrashDump("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static string? WriteMaskedCrashDump(string source, Exception exception)
    {
        try
        {
            var crashDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RolloutBay",
                "crash-logs");
            Directory.CreateDirectory(crashDir);

            var filePath = Path.Combine(crashDir, $"crash-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.log");
            var raw = $"[{DateTimeOffset.UtcNow:O}] Source={source}\nType={exception.GetType().FullName}\nMessage={exception.Message}\nStackTrace:\n{exception.StackTrace}\n";
            var (masked, _, _) = DiagnosticSanitizer.SanitizeText(raw);
            File.WriteAllText(filePath, masked);
            return filePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
