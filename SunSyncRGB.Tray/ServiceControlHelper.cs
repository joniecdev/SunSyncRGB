using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SunSyncRGB.Tray;

internal enum ServiceState
{
    NotInstalled,
    Stopped,
    StartPending,
    StopPending,
    Running,
    Unknown
}

internal static class ServiceControlHelper
{
    public const string ServiceName = "SunSyncRGBService";
    public const string RunRegistrySubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public const string RunRegistryValueName = "SunSyncRGB";

    public static ServiceState QueryServiceState()
    {
        var scManager = UI.Win32Native.OpenSCManagerW(null, null, UI.Win32Native.SC_MANAGER_CONNECT);
        if (scManager == IntPtr.Zero)
        {
            return ServiceState.Unknown;
        }

        try
        {
            var service = UI.Win32Native.OpenServiceW(scManager, ServiceName, UI.Win32Native.SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                return Marshal.GetLastWin32Error() == UI.Win32Native.ERROR_SERVICE_DOES_NOT_EXIST
                    ? ServiceState.NotInstalled
                    : ServiceState.Unknown;
            }

            try
            {
                if (!UI.Win32Native.QueryServiceStatus(service, out var status))
                {
                    return ServiceState.Unknown;
                }

                return status.dwCurrentState switch
                {
                    UI.Win32Native.SERVICE_STOPPED => ServiceState.Stopped,
                    UI.Win32Native.SERVICE_START_PENDING => ServiceState.StartPending,
                    UI.Win32Native.SERVICE_STOP_PENDING => ServiceState.StopPending,
                    UI.Win32Native.SERVICE_RUNNING => ServiceState.Running,
                    _ => ServiceState.Unknown
                };
            }
            finally
            {
                _ = UI.Win32Native.CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = UI.Win32Native.CloseServiceHandle(scManager);
        }
    }

    public static bool IsStartWithWindowsEnabled()
    {
        return IsServiceAutoStart() && HasRunRegistryEntry();
    }

    public static bool EnsureServiceRunningBeforeTrayStart(bool isAutostart)
    {
        if (isAutostart)
        {
            return WaitForServiceAtAutostart();
        }

        var state = QueryServiceState();
        if (state is ServiceState.Running or ServiceState.StartPending)
        {
            return true;
        }

        if (state == ServiceState.NotInstalled)
        {
            _ = UI.Win32Native.MessageBoxW(
                IntPtr.Zero,
                "The SunSyncRGB background service is not installed. Please run the SunSyncRGB installer.",
                "SunSyncRGB",
                UI.Win32Native.MB_OK | UI.Win32Native.MB_ICONINFORMATION | UI.Win32Native.MB_SETFOREGROUND);
            return false;
        }

        var answer = UI.Win32Native.MessageBoxW(
            IntPtr.Zero,
            "The SunSyncRGB background service required by this app is currently stopped.\n\nWould you like to start it now? (Administrator rights required)",
            "SunSyncRGB",
            UI.Win32Native.MB_YESNO | UI.Win32Native.MB_ICONQUESTION | UI.Win32Native.MB_SETFOREGROUND);

        if (answer != UI.Win32Native.IDYES)
        {
            return false;
        }

        return TryStartServiceElevated();
    }

    public static bool TryStartServiceElevated()
    {
        if (!RunScElevated($"start {ServiceName}"))
        {
            return false;
        }

        return WaitForServiceState(
            s => s is ServiceState.Running or ServiceState.StartPending,
            timeout: TimeSpan.FromSeconds(10));
    }

    public static bool TryStopServiceElevated()
    {
        if (!RunScElevated($"stop {ServiceName}"))
        {
            return false;
        }

        return WaitForServiceState(
            s => s is ServiceState.Stopped or ServiceState.NotInstalled,
            timeout: TimeSpan.FromSeconds(10));
    }

    public static bool TrySetStartWithWindowsElevated(bool enabled)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = enabled ? "--set-autostart on" : "--set-autostart off",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit(15000);
            return proc.HasExited && proc.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == UI.Win32Native.ERROR_CANCELLED)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool ApplySetStartWithWindowsAsAdmin(bool enabled)
    {
        try
        {
            var scPath = GetScExePath();
            var startMode = enabled ? "auto" : "demand";
            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = scPath,
                Arguments = $"config {ServiceName} start= {startMode}",
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                if (proc is null)
                {
                    return false;
                }

                proc.WaitForExit(10000);
                if (!proc.HasExited || proc.ExitCode != 0)
                {
                    return false;
                }
            }

            using var runKey = Registry.LocalMachine.OpenSubKey(RunRegistrySubKey, writable: true);
            if (runKey is null)
            {
                return false;
            }

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }

                var fullExePath = Path.GetFullPath(exePath);
                runKey.SetValue(RunRegistryValueName, $"\"{fullExePath}\" --autostart", RegistryValueKind.String);
            }
            else
            {
                runKey.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> IsServicePermanentlyStoppedAsync(CancellationToken cancellationToken)
    {
        var first = QueryServiceState();
        if (first is not (ServiceState.Stopped or ServiceState.NotInstalled))
        {
            return false;
        }

        try
        {
            // Brief confirmation delay so a rapid service restart or in-place upgrade does not close the tray prematurely.
            await Task.Delay(TimeSpan.FromSeconds(2.5), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        var second = QueryServiceState();
        return second is ServiceState.Stopped or ServiceState.NotInstalled;
    }

    private static bool WaitForServiceAtAutostart()
    {
        var deadline = Environment.TickCount64 + 15_000;
        var stoppedDeadline = Environment.TickCount64 + 5_000;

        while (Environment.TickCount64 < deadline)
        {
            var state = QueryServiceState();
            if (state == ServiceState.Running)
            {
                return true;
            }

            if (state == ServiceState.NotInstalled)
            {
                return false;
            }

            if (state == ServiceState.Stopped && Environment.TickCount64 >= stoppedDeadline)
            {
                return false;
            }

            Thread.Sleep(500);
        }

        return QueryServiceState() is ServiceState.Running or ServiceState.StartPending;
    }

    private static bool WaitForServiceState(Func<ServiceState, bool> predicate, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate(QueryServiceState()))
            {
                return true;
            }

            Thread.Sleep(250);
        }

        return predicate(QueryServiceState());
    }

    private static bool IsServiceAutoStart()
    {
        var scManager = UI.Win32Native.OpenSCManagerW(null, null, UI.Win32Native.SC_MANAGER_CONNECT);
        if (scManager == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var service = UI.Win32Native.OpenServiceW(scManager, ServiceName, UI.Win32Native.SERVICE_QUERY_CONFIG);
            if (service == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                _ = UI.Win32Native.QueryServiceConfigW(service, IntPtr.Zero, 0, out var bytesNeeded);
                if (bytesNeeded < 12)
                {
                    return false;
                }

                var buffer = Marshal.AllocHGlobal((int)bytesNeeded);
                try
                {
                    if (!UI.Win32Native.QueryServiceConfigW(service, buffer, bytesNeeded, out _))
                    {
                        return false;
                    }

                    // QUERY_SERVICE_CONFIGW layout: offset 0 = dwServiceType (4B), offset 4 = dwStartType (4B).
                    var startType = (uint)Marshal.ReadInt32(buffer, 4);
                    return startType == UI.Win32Native.SERVICE_AUTO_START;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                _ = UI.Win32Native.CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = UI.Win32Native.CloseServiceHandle(scManager);
        }
    }

    private static bool HasRunRegistryEntry()
    {
        try
        {
            using var runKey = Registry.LocalMachine.OpenSubKey(RunRegistrySubKey, writable: false);
            var value = runKey?.GetValue(RunRegistryValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    private static bool RunScElevated(string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = GetScExePath(),
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit(15000);
            return proc.HasExited;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == UI.Win32Native.ERROR_CANCELLED)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string GetScExePath()
    {
        var candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe");
        return File.Exists(candidate) ? candidate : "sc.exe";
    }
}
