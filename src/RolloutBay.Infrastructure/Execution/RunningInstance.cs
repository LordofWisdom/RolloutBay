using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// One window per program file: a second start shows the window that is already there, also one that was closed while its
/// updates go on. Two windows would overwrite each other's sets and update the same apps at once. The signal carries no
/// data: it can only show the window.
/// </summary>
public static class RunningInstance
{
    private const uint AnyProcess = uint.MaxValue;
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Takes the name before the window exists, so two starts at the same moment do not open two windows. Null: another
    /// program has it. Signals that arrive before <see cref="Listen"/> are kept until then.
    /// </summary>
    public static IDisposable? TryClaim(string programPath)
    {
        var name = NameFor(programPath);
        try
        {
            var events = new Events(name);
            if (events.IsNew) return events;
            events.Dispose();
        }
        catch (Exception ex) when (IsNameTaken(ex))
        {
        }

        return null;
    }

    /// <param name="onShow">Called on a thread of the pool for every second start. False or an error: the window could not be shown.</param>
    public static IDisposable Listen(string programPath, Func<bool> onShow)
    {
        ArgumentNullException.ThrowIfNull(onShow);
        var name = NameFor(programPath);
        try
        {
            return new Listener(name, onShow);
        }
        catch (Exception ex) when (IsNameTaken(ex))
        {
            return new Nobody(); // A second window is better than no window.
        }
    }

    public static bool Exists(string programPath)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(NameFor(programPath), out var signal)) return false;
            signal.Dispose();
            return true;
        }
        catch (Exception ex) when (IsNameTaken(ex))
        {
            return false;
        }
    }

    /// <summary>True when a running window confirmed that it is visible now. One that does not answer does not block a new start.</summary>
    public static bool TryShow(string programPath, TimeSpan? limit = null)
    {
        var name = NameFor(programPath);
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var signal)) return false;
            using (signal)
            {
                if (!EventWaitHandle.TryOpenExisting(name + AnswerSuffix, out var answer)) return false;
                using (answer)
                {
                    // Windows lets only the program that the user just started hand over the foreground.
                    _ = AllowSetForegroundWindow(AnyProcess);
                    answer.Reset();
                    var end = DateTime.UtcNow + (limit ?? AnswerLimit);
                    do
                    {
                        // Again and again: of several starts at the same moment, each may miss the answer to another one.
                        signal.Set();
                        if (answer.WaitOne(AskAgainAfter)) return true;
                    }
                    while (DateTime.UtcNow < end);
                    return false;
                }
            }
        }
        catch (Exception ex) when (IsNameTaken(ex))
        {
            return false; // For example a window with more rights.
        }
    }

    private static readonly TimeSpan AskAgainAfter = TimeSpan.FromMilliseconds(250);

    private const string AnswerSuffix = ".Shown";

    // "Local" keeps it inside the Windows session. Two portable copies are two programs.
    public static string NameFor(string programPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(programPath);
        return @"Local\RolloutBay.Show." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(programPath).ToUpperInvariant())))[..32];
    }

    private static bool IsNameTaken(Exception ex) => ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException;

    private sealed class Nobody : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class Events : IDisposable
    {
        public Events(string name)
        {
            // The answer first: whoever finds the signal also needs the answer.
            Answer = new EventWaitHandle(false, EventResetMode.ManualReset, name + AnswerSuffix);
            try
            {
                Signal = new EventWaitHandle(false, EventResetMode.AutoReset, name, out var isNew);
                IsNew = isNew;
            }
            catch
            {
                Answer.Dispose();
                throw;
            }
        }

        public EventWaitHandle Signal { get; }

        public EventWaitHandle Answer { get; }

        public bool IsNew { get; }

        public void Dispose()
        {
            Signal.Dispose();
            Answer.Dispose();
        }
    }

    private sealed class Listener : IDisposable
    {
        private readonly Events _events;
        private readonly RegisteredWaitHandle _wait;
        private readonly Lock _lock = new();
        private bool _disposed;

        public Listener(string name, Func<bool> onShow)
        {
            _events = new Events(name);
            _wait = ThreadPool.RegisterWaitForSingleObject(_events.Signal, (_, _) => Answer(onShow), null, Timeout.Infinite, executeOnlyOnce: false);
        }

        public void Dispose()
        {
            _wait.Unregister(null);
            lock (_lock)
            {
                _disposed = true;
                _events.Dispose();
            }
        }

        private void Answer(Func<bool> onShow)
        {
            try
            {
                if (!onShow()) return;
            }
            catch (Exception)
            {
                return; // Nobody catches an error on this thread; it would end the program in the middle of an installation.
            }

            lock (_lock)
            {
                if (!_disposed) _events.Answer.Set();
            }
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
