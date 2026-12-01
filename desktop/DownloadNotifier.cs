using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace YouTubeMusicDownloader.Desktop;

/// <summary>Shows a Windows notification (and flashes the taskbar button) when a download finishes.</summary>
public sealed class DownloadNotifier : IDisposable
{
    private const int NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const int NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10;
    private const int NiifUser = 0x4, NiifLargeIcon = 0x20;
    private readonly Window window;
    private readonly DispatcherTimer removeTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private IntPtr icon;
    private bool added;

    public DownloadNotifier(Window window)
    {
        this.window = window;
        removeTimer.Tick += (_, _) => RemoveIcon();
    }

    public static string Summary(int downloaded, int failed) => (downloaded, failed) switch {
        (0, 0) => "Playlist order saved. No new songs needed downloading.",
        (_, 0) => $"{downloaded} {(downloaded == 1 ? "song" : "songs")} downloaded.",
        (0, _) => $"{failed} {(failed == 1 ? "song" : "songs")} failed. Open the app and select Retry failed.",
        _ => $"{downloaded} downloaded · {failed} failed. Open the app and select Retry failed.",
    };

    public void Notify(string title, string message)
    {
        try {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            FlashTaskbar(handle);
            if (icon == IntPtr.Zero) icon = ExtractIcon(IntPtr.Zero, Environment.ProcessPath ?? "", 0);
            var data = new NotifyIconData {
                cbSize = Marshal.SizeOf<NotifyIconData>(), hWnd = handle, uID = 1,
                uFlags = NifIcon | NifTip | NifInfo, hIcon = icon, szTip = "YouTube Music Downloader",
                szInfoTitle = Trim(title, 63), szInfo = Trim(message, 255),
                dwInfoFlags = icon != IntPtr.Zero ? NiifUser | NiifLargeIcon : 0x1, hBalloonIcon = icon,
            };
            added = Shell_NotifyIcon(added ? NimModify : NimAdd, ref data) || added;
            removeTimer.Stop();
            removeTimer.Start();
        } catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or ExternalException) {
            // Notifications are a convenience; the in-app status already shows the result.
        }
    }

    private void FlashTaskbar(IntPtr handle)
    {
        if (window.IsActive) return;
        var flash = new FlashInfo { cbSize = (uint)Marshal.SizeOf<FlashInfo>(), hwnd = handle, dwFlags = 0x3 | 0xC, uCount = 0 };
        FlashWindowEx(ref flash);
    }

    private static string Trim(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private void RemoveIcon()
    {
        removeTimer.Stop();
        if (!added) return;
        var data = new NotifyIconData { cbSize = Marshal.SizeOf<NotifyIconData>(), hWnd = new WindowInteropHelper(window).Handle, uID = 1 };
        Shell_NotifyIcon(NimDelete, ref data);
        added = false;
    }

    public void Dispose()
    {
        RemoveIcon();
        if (icon != IntPtr.Zero) { DestroyIcon(icon); icon = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr instance, string file, int index);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
