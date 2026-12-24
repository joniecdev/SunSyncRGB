using SunSyncRGB.Tray.UI;

namespace SunSyncRGB.Tray;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Win32Native.EnablePerMonitorV2DpiAwareness();

        // Elevated helper mode invoked via UAC to toggle Start with Windows atomically (service StartType + Run key).
        if (args.Length >= 2 && string.Equals(args[0], "--set-autostart", StringComparison.OrdinalIgnoreCase))
        {
            var enable = string.Equals(args[1], "on", StringComparison.OrdinalIgnoreCase);
            return ServiceControlHelper.ApplySetStartWithWindowsAsAdmin(enable) ? 0 : 1;
        }

        var isAutostart = args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));

        // Per-session single-instance mutex so Fast User Switching allows one tray icon per logged-in Windows user
        using var singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\SunSyncRGB.Tray.SingleInstance",
            createdNew: out var isFirstInstanceInSession);

        if (!isFirstInstanceInSession)
        {
            return 0;
        }

        if (!ServiceControlHelper.EnsureServiceRunningBeforeTrayStart(isAutostart))
        {
            return 0;
        }

        using var host = new NativeTrayHost();
        host.Run();
        return 0;
    }
}
