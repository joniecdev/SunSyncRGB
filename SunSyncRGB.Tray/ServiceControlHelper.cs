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
    private const uint ServiceDemandStart = 3;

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
            var runValue = string.Empty;
            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }

                runValue = $"\"{Path.GetFullPath(exePath)}\" --autostart";
            }

            using var runKey = Registry.LocalMachine.OpenSubKey(RunRegistrySubKey, writable: true);
            if (runKey is null || !TryGetServiceStartType(out var previousStartType))
            {
                return false;
            }

            var previousValueExists = runKey.GetValueNames()
                .Contains(RunRegistryValueName, StringComparer.OrdinalIgnoreCase);
            var previousValue = previousValueExists
                ? runKey.GetValue(RunRegistryValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                : null;
            var previousValueKind = previousValueExists
                ? runKey.GetValueKind(RunRegistryValueName)
                : RegistryValueKind.String;
            if (previousValueExists && previousValue is null)
            {
                return false;
            }

            try
            {
                if (enabled)
                {
                    runKey.SetValue(RunRegistryValueName, runValue, RegistryValueKind.String);
                }
                else
                {
                    runKey.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
                }
            }
            catch
            {
                RestoreRunRegistryValue(runKey, previousValueExists, previousValue, previousValueKind);
                return false;
            }

            var requestedStartType = enabled
                ? UI.Win32Native.SERVICE_AUTO_START
                : ServiceDemandStart;
            if (TryConfigureServiceStartType(requestedStartType))
            {
                return true;
            }

            _ = TryConfigureServiceStartType(previousStartType);
            RestoreRunRegistryValue(runKey, previousValueExists, previousValue, previousValueKind);
            return false;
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
        return TryGetServiceStartType(out var startType) &&
            startType == UI.Win32Native.SERVICE_AUTO_START;
    }

    private static bool TryGetServiceStartType(out uint startType)
    {
        startType = 0;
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

                    startType = (uint)Marshal.ReadInt32(buffer, 4);
                    return true;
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

    private static bool TryConfigureServiceStartType(uint startType)
    {
        var startMode = startType switch
        {
            0 => "boot",
            1 => "system",
            UI.Win32Native.SERVICE_AUTO_START => "auto",
            ServiceDemandStart => "demand",
            4 => "disabled",
            _ => null
        };
        if (startMode is null)
        {
            return false;
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = GetScExePath(),
                Arguments = $"config {ServiceName} start= {startMode}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null)
            {
                return false;
            }

            if (!proc.WaitForExit(10000))
            {
                proc.Kill();
                proc.WaitForExit();
                return false;
            }

            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void RestoreRunRegistryValue(
        RegistryKey runKey,
        bool valueExists,
        object? value,
        RegistryValueKind valueKind)
    {
        try
        {
            if (valueExists && value is not null)
            {
                runKey.SetValue(RunRegistryValueName, value, valueKind);
            }
            else
            {
                runKey.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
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
