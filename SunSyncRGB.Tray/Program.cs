using SunSyncRGB.Tray.UI;

namespace SunSyncRGB.Tray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Win32Native.EnablePerMonitorV2DpiAwareness();

        // Per-session single-instance mutex so Fast User Switching allows one tray icon per logged-in Windows user
        using var singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\SunSyncRGB.Tray.SingleInstance",
            createdNew: out var isFirstInstanceInSession);

        if (!isFirstInstanceInSession)
        {
            return;
        }

        using var host = new NativeTrayHost();
        host.Run();
    }
}
