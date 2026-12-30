using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace RolloutBay.Desktop.Services;

/// <summary>
/// One Windows notification from a process without a window. It uses the notification area, because the modern
/// notification API needs an installed package identity, which a portable copy does not have.
/// </summary>
public sealed class WindowsNotification : IDisposable
{
    private const int NotifyMessage = 0x8001;
    private const int BalloonClicked = 0x405;
    private const int LeftButtonUp = 0x202;
    private const uint AddIcon = 0;
    private const uint DeleteIcon = 2;
    private const uint HasMessage = 1;
    private const uint HasIcon = 2;
    private const uint HasTip = 4;
    private const uint HasBalloon = 0x10;
    private static readonly IntPtr MessageOnlyParent = -3;

    private readonly HwndSource _window;
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NotifyIconData _data;

    private WindowsNotification(string title, string text)
    {
        _window = new HwndSource(new HwndSourceParameters("RolloutBay") { ParentWindow = MessageOnlyParent, WindowStyle = 0 });
        _window.AddHook(OnMessage);
        _ = ExtractIconEx(Environment.ProcessPath!, 0, out var largeIcon, IntPtr.Zero, 1);
        _data = new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(),
            Window = _window.Handle,
            Id = 1,
            Flags = HasMessage | HasTip | HasBalloon | (largeIcon != IntPtr.Zero ? HasIcon : 0),
            CallbackMessage = NotifyMessage,
            Icon = largeIcon,
            Tip = "RolloutBay",
            Info = Shorten(text, 255),
            InfoTitle = Shorten(title, 63) // No "quiet time" flag: it hides everything in the first hour of a new Windows account.
        };
    }

    /// <summary>
    /// True when the user clicked it. Windows hides the message after a few seconds, but keeps it in the notification centre
    /// for as long as this entry exists.
    /// </summary>
    public static async Task<bool> ShowAsync(string title, string text, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var notification = new WindowsNotification(title, text);
        if (!ShellNotifyIcon(AddIcon, ref notification._data)) return false;
        try { return await notification._answer.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(true); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return false; }
    }

    public void Dispose()
    {
        _ = ShellNotifyIcon(DeleteIcon, ref _data);
        if (_data.Icon != IntPtr.Zero) _ = DestroyIcon(_data.Icon);
        _window.Dispose();
    }

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != NotifyMessage) return IntPtr.Zero;
        handled = true;
        switch (lParam.ToInt64() & 0xFFFF)
        {
            case BalloonClicked or LeftButtonUp:
                _answer.TrySetResult(true);
                break;
        }

        return IntPtr.Zero;
    }

    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr largeIcon, IntPtr smallIcon, uint count);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public uint InfoFlags;
        public Guid ItemId;
        public IntPtr BalloonIcon;
    }
}
