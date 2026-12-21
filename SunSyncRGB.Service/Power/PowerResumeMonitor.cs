using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace SunSyncRGB.Service.Power;

/// <summary>
/// Registers a native Win32 <c>PowerRegisterSuspendResumeNotification</c> callback (<c>DEVICE_NOTIFY_CALLBACK</c>)
/// so suspend/resume notifications work reliably inside Session 0 Windows Services without a window message loop.
/// </summary>
public sealed class PowerResumeMonitor : IDisposable
{
    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_APMSUSPEND = 0x0004;
    private const uint PBT_APMRESUMESUSPEND = 0x0007;
    private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const uint ERROR_SUCCESS = 0;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public DeviceNotifyCallbackRoutine Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags,
        ref DeviceNotifySubscribeParameters recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    private readonly Action<string> _onResume;
    private readonly Action? _onSuspend;
    private readonly ILogger _logger;

    // Must remain rooted on the instance for the entire registration lifetime so GC never collects the unmanaged thunk.
    private readonly DeviceNotifyCallbackRoutine _callbackDelegate;
    private readonly object _sync = new();

    private IntPtr _registrationHandle;
    private bool _disposed;

    public PowerResumeMonitor(Action<string> onResume, ILogger logger, Action? onSuspend = null)
    {
        ArgumentNullException.ThrowIfNull(onResume);
        ArgumentNullException.ThrowIfNull(logger);

        _onResume = onResume;
        _onSuspend = onSuspend;
        _logger = logger;
        _callbackDelegate = OnPowerBroadcastCallback;
    }

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_registrationHandle != IntPtr.Zero)
            {
                return;
            }

            try
            {
                var parameters = new DeviceNotifySubscribeParameters
                {
                    Callback = _callbackDelegate,
                    Context = IntPtr.Zero
                };

                var result = PowerRegisterSuspendResumeNotification(
                    DEVICE_NOTIFY_CALLBACK,
                    ref parameters,
                    out var handle);

                if (result == ERROR_SUCCESS && handle != IntPtr.Zero)
                {
                    _registrationHandle = handle;
                    _logger.LogInformation("Registered Win32 PowerRegisterSuspendResumeNotification callback.");
                }
                else
                {
                    _logger.LogWarning(
                        "PowerRegisterSuspendResumeNotification returned Win32 status {Win32Error}; relying on timer clock-jump fallback.",
                        result);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to register native power notification; relying on timer clock-jump fallback.");
            }
        }
    }

    private uint OnPowerBroadcastCallback(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type == PBT_APMSUSPEND)
            {
                _onSuspend?.Invoke();
            }
            else if (type is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
            {
                var eventName = type == PBT_APMRESUMEAUTOMATIC
                    ? "PBT_APMRESUMEAUTOMATIC"
                    : "PBT_APMRESUMESUSPEND";
                _onResume(eventName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception inside Win32 power notification callback.");
        }

        return ERROR_SUCCESS;
    }

    public void Dispose()
    {
        IntPtr handleToUnregister;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            handleToUnregister = _registrationHandle;
            _registrationHandle = IntPtr.Zero;
        }

        if (handleToUnregister != IntPtr.Zero)
        {
            try
            {
                _ = PowerUnregisterSuspendResumeNotification(handleToUnregister);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error while unregistering Win32 power notification handle.");
            }
        }

        GC.KeepAlive(_callbackDelegate);
    }
}
