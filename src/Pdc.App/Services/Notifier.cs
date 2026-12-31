using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Pdc.App.Services;

/// <summary>Gets the user's attention when PDC isn't in front: a Windows notification, and PDC flashing in the taskbar.</summary>
internal sealed class Notifier : IDisposable
{
    private bool _ready, _tried;

    /// <summary>The user clicked a notification. Not on the UI thread.</summary>
    public event Action? Clicked;

    public void Show(Window window, string title, string text)
    {
        var flash = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = Handle(window), Flags = 2 | 12, Count = 3 }; // taskbar, until it's in front
        FlashWindowEx(ref flash);
        try
        {
            if (!_tried)
            {
                _tried = true;
                if (!AppNotificationManager.IsSupported()) return;
                AppNotificationManager.Default.NotificationInvoked += (_, _) => Clicked?.Invoke();
                AppNotificationManager.Default.Register();
                _ready = true;
            }
            if (_ready) AppNotificationManager.Default.Show(new AppNotificationBuilder().AddText(title).AddText(text).BuildNotification());
        }
        catch (Exception ex) { Log.Write($"No notification: {ex.Message}"); }
    }

    private static nint Handle(Window w) => WinRT.Interop.WindowNative.GetWindowHandle(w);
    public static bool IsInFront(Window w) => GetForegroundWindow() == Handle(w);

    public static void BringForward(Window w)
    {
        if (w.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        w.Activate();
        SetForegroundWindow(Handle(w));
    }

    public void Dispose()
    {
        if (!_ready) return;
        _ready = false;
        try { AppNotificationManager.Default.Unregister(); } catch (Exception ex) { Log.Write($"Notifications: {ex.Message}"); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FlashWindowEx(ref FlashInfo f);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint w);
}
