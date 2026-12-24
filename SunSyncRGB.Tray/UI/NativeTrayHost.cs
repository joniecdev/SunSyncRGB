using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SunSyncRGB.Shared;
using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.Security;
using SunSyncRGB.Shared.State;
using SunSyncRGB.Shared.UI;
using SunSyncRGB.Tray.Ipc;

namespace SunSyncRGB.Tray.UI;

/// <summary>
/// Lightweight, pure-Win32 windowless system tray host modeled after PowerToys Awake:
/// - Handles both LPM (WM_LBUTTONUP) and PPM (WM_RBUTTONUP) identically.
/// - Uses native Windows 11 TrackPopupMenuEx (rounded corners, native shadows, automatic Dark/Light mode).
/// - Renders monochrome shape-based 32-bit ARGB icons matching the Windows 11 taskbar theme (dark/light).
/// - Recovers automatically when explorer.exe restarts (TaskbarCreated) and reacts live to theme/DPI changes.
/// </summary>
public sealed class NativeTrayHost : IDisposable
{
    private const string WindowClassName = "SunSyncRGB.Tray.MessageWindow";
    private const uint TrayIconId = 1;
    private const uint WM_TRAY_CALLBACK = Win32Native.WM_APP + 1;
    private const uint WM_STATUS_UPDATED = Win32Native.WM_APP + 2;
    private const long MenuReopenDebounceMs = 180;

    private static readonly TimeSpan OpeningFallbackTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(2);

    private readonly NamedPipeIpcClient _ipcClient = new();
    private readonly TrayIconCache _iconCache = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Win32Native.WndProcDelegate _wndProcDelegate;
    private readonly object _pendingStatusLock = new();

    private IntPtr _hInstance;
    private IntPtr _hwnd;
    private uint _taskbarCreatedMsg;
    private bool _iconAdded;
    private bool _menuOpen;
    private long _lastMenuClosedTick;
    private bool _disposed;

    private int _iconSize;
    private bool _lightTaskbar;
    private StatusDto? _currentStatus;
    private StatusDto? _pendingStatus;
    private bool _hasPendingStatus;

    public NativeTrayHost()
    {
        _wndProcDelegate = WndProc;
    }

    public void Run()
    {
        Win32Native.EnableNativeDarkLightMenus();

        _taskbarCreatedMsg = Win32Native.RegisterWindowMessageW("TaskbarCreated");

        CreateHiddenWindow();
        _iconSize = Win32Native.GetTrayIconPixelSize(_hwnd);
        _lightTaskbar = IsSystemUsingLightTaskbar();
        AddOrUpdateTrayIcon(add: true);

        // Start background live event subscription to SunSyncRGBEvents
        _ = Task.Run(() => _ipcClient.RunEventsListenerLoopAsync(OnBackgroundStatusEvent, _shutdownCts.Token));

        try
        {
            while (Win32Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                _ = Win32Native.TranslateMessage(ref msg);
                _ = Win32Native.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            CleanupNativeResources();
            GC.KeepAlive(_wndProcDelegate);
        }
    }

    private void CreateHiddenWindow()
    {
        _hInstance = Win32Native.GetModuleHandleW(null);

        var wc = new Win32Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = _hInstance,
            lpszClassName = WindowClassName
        };

        if (Win32Native.RegisterClassExW(ref wc) == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to register Win32 tray window class.");
        }

        _ = Win32Native.GetCursorPos(out var initialPos);

        // Top-level invisible WS_POPUP tool window (NOT HWND_MESSAGE, and non-zero 16x16 bounds):
        // - Top-level so it receives Explorer broadcasts like TaskbarCreated and WM_SETTINGCHANGE.
        // - Non-empty 16x16 rectangle so MonitorFromWindow / GetDpiForWindow resolves the real monitor DPI
        //   (an empty 0x0 dwStyle=0 rect falls back to 96 DPI and renders TrackPopupMenuEx undersized on 150%+ 4K displays).
        _hwnd = Win32Native.CreateWindowExW(
            dwExStyle: Win32Native.WS_EX_TOOLWINDOW,
            lpClassName: WindowClassName,
            lpWindowName: "SunSyncRGB Tray",
            dwStyle: Win32Native.WS_POPUP,
            x: initialPos.X,
            y: initialPos.Y,
            nWidth: 16,
            nHeight: 16,
            hWndParent: IntPtr.Zero,
            hMenu: IntPtr.Zero,
            hInstance: _hInstance,
            lpParam: IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create hidden Win32 tray window.");
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            // Explorer restarted — re-register tray icon immediately.
            _iconAdded = false;
            RefreshVisualMetrics();
            AddOrUpdateTrayIcon(add: true);
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case WM_TRAY_CALLBACK:
            {
                var mouseEvent = (uint)(lParam.ToInt64() & 0xFFFF);
                if (mouseEvent is Win32Native.WM_LBUTTONUP or Win32Native.WM_RBUTTONUP)
                {
                    OnTrayIconClicked();
                }
                return IntPtr.Zero;
            }

            case WM_STATUS_UPDATED:
            {
                ApplyPendingStatusOnUiThread();
                return IntPtr.Zero;
            }

            case Win32Native.WM_DPICHANGED:
            {
                if (lParam != IntPtr.Zero)
                {
                    var suggested = Marshal.PtrToStructure<Win32Native.RECT>(lParam);
                    var width = Math.Max(16, suggested.Right - suggested.Left);
                    var height = Math.Max(16, suggested.Bottom - suggested.Top);
                    _ = Win32Native.SetWindowPos(
                        hWnd,
                        IntPtr.Zero,
                        suggested.Left,
                        suggested.Top,
                        width,
                        height,
                        Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);
                }

                Win32Native.RefreshNativeMenuTheme();
                if (RefreshVisualMetrics())
                {
                    AddOrUpdateTrayIcon(add: !_iconAdded);
                }
                return IntPtr.Zero;
            }

            case Win32Native.WM_SETTINGCHANGE:
            case Win32Native.WM_DISPLAYCHANGE:
            {
                Win32Native.RefreshNativeMenuTheme();
                if (RefreshVisualMetrics())
                {
                    AddOrUpdateTrayIcon(add: !_iconAdded);
                }
                return IntPtr.Zero;
            }

            case Win32Native.WM_QUERYENDSESSION:
                return new IntPtr(1);

            case Win32Native.WM_ENDSESSION:
                if (wParam != UIntPtr.Zero)
                {
                    RemoveTrayIcon();
                    Win32Native.PostQuitMessage(0);
                }
                return IntPtr.Zero;

            case Win32Native.WM_CLOSE:
                _ = Win32Native.DestroyWindow(hWnd);
                return IntPtr.Zero;

            case Win32Native.WM_DESTROY:
                RemoveTrayIcon();
                Win32Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return Win32Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private int _serviceStopCheckRunning;

    private void OnBackgroundStatusEvent(StatusDto? status)
    {
        if (_disposed)
        {
            return;
        }

        lock (_pendingStatusLock)
        {
            _pendingStatus = status;
            _hasPendingStatus = true;
        }

        var hwnd = _hwnd;
        if (hwnd != IntPtr.Zero)
        {
            _ = Win32Native.PostMessageW(hwnd, WM_STATUS_UPDATED, UIntPtr.Zero, IntPtr.Zero);
        }

        if (status is null && Interlocked.CompareExchange(ref _serviceStopCheckRunning, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await ServiceControlHelper.IsServicePermanentlyStoppedAsync(_shutdownCts.Token).ConfigureAwait(false))
                    {
                        var targetHwnd = _hwnd;
                        if (!_disposed && targetHwnd != IntPtr.Zero)
                        {
                            _ = Win32Native.PostMessageW(targetHwnd, Win32Native.WM_CLOSE, UIntPtr.Zero, IntPtr.Zero);
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _serviceStopCheckRunning, 0);
                }
            });
        }
    }

    private void ApplyPendingStatusOnUiThread()
    {
        StatusDto? status;
        lock (_pendingStatusLock)
        {
            if (!_hasPendingStatus)
            {
                return;
            }

            status = _pendingStatus;
            _hasPendingStatus = false;
        }

        _currentStatus = status;
        AddOrUpdateTrayIcon(add: !_iconAdded);
    }

    private void OnTrayIconClicked()
    {
        if (_disposed || _menuOpen)
        {
            return;
        }

        // Prevent immediate reopen when the user clicked the tray icon specifically to dismiss an open menu.
        if (Environment.TickCount64 - _lastMenuClosedTick < MenuReopenDebounceMs)
        {
            return;
        }

        _menuOpen = true;
        try
        {
            // Refresh via GetStatus with ~500 ms timeout fallback before showing the popup menu.
            var freshStatus = Task.Run(() => _ipcClient.TryGetStatusAsync(OpeningFallbackTimeout, _shutdownCts.Token))
                .GetAwaiter()
                .GetResult();

            _currentStatus = freshStatus;
            if (RefreshVisualMetrics())
            {
                Win32Native.RefreshNativeMenuTheme();
            }
            AddOrUpdateTrayIcon(add: !_iconAdded);

            ShowNativeContextMenu(freshStatus);
        }
        finally
        {
            _menuOpen = false;
            _lastMenuClosedTick = Environment.TickCount64;
        }
    }

    private void ShowNativeContextMenu(StatusDto? status)
    {
        if (!Win32Native.GetCursorPos(out var cursor))
        {
            return;
        }

        // Move the invisible owner window onto the exact monitor where the tray icon was clicked
        // BEFORE CreatePopupMenu / TrackPopupMenuEx so GetDpiForWindow(_hwnd) matches that monitor's DPI
        // (e.g. 144 DPI at 150% scaling on 4K, even in mixed-DPI multi-monitor setups).
        _ = Win32Native.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            cursor.X,
            cursor.Y,
            16,
            16,
            Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);

        var prevDpiContext = Win32Native.SetThreadDpiAwarenessContext(Win32Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        var hRootMenu = IntPtr.Zero;

        try
        {
            hRootMenu = Win32Native.CreatePopupMenu();
            if (hRootMenu == IntPtr.Zero)
            {
                return;
            }

            var actions = new Dictionary<uint, Action>();
            uint nextCommandId = 1000;

            uint RegisterAction(Action action)
            {
                var id = nextCommandId++;
                actions[id] = action;
                return id;
            }

            var isOnline = status is not null;

            if (isOnline && !status!.OpenRgbConnected)
            {
                _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_STRING | Win32Native.MF_GRAYED, UIntPtr.Zero, "OpenRGB SDK: Not connected");
                _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_SEPARATOR, UIntPtr.Zero, null);
            }

            // 1. "Active profile" submenu
            if (isOnline)
            {
                var hActiveProfileMenu = BuildActiveProfileSubmenu(status!, RegisterAction);
                if (hActiveProfileMenu != IntPtr.Zero)
                {
                    _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_POPUP, (UIntPtr)hActiveProfileMenu, "Active profile");
                }
            }
            else
            {
                _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_STRING | Win32Native.MF_GRAYED, UIntPtr.Zero, "Active profile");
            }

            // 2. "Auto theme" submenu
            if (isOnline)
            {
                var hAutoThemeMenu = BuildAutoThemeSubmenu(status!, RegisterAction);
                if (hAutoThemeMenu != IntPtr.Zero)
                {
                    _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_POPUP, (UIntPtr)hAutoThemeMenu, "Auto theme");
                }
            }
            else
            {
                _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_STRING | Win32Native.MF_GRAYED, UIntPtr.Zero, "Auto theme");
            }

            // 3. "Force night" toggle (enabled only in Auto mode)
            var forceNightEnabled = isOnline && status!.Mode == OperatingMode.Auto;
            var forceNightFlags = Win32Native.MF_STRING
                | (forceNightEnabled ? 0u : Win32Native.MF_GRAYED)
                | (isOnline && status!.OverrideToNight ? Win32Native.MF_CHECKED : 0u);
            var forceNightId = forceNightEnabled
                ? RegisterAction(() => SendCommandFireAndForget(new IpcRequest(IpcCommandType.SetOverrideToNight, Enabled: !status!.OverrideToNight)))
                : 0u;
            _ = Win32Native.AppendMenuW(hRootMenu, forceNightFlags, (UIntPtr)forceNightId, "Force night");

            // 4. "Auto revert (HH:mm)" toggle
            var resetTimeText = status?.AutoRevertTime ?? ReadFallbackAutoRevertTime();
            var autoRevertFlags = Win32Native.MF_STRING
                | (isOnline ? 0u : Win32Native.MF_GRAYED)
                | (isOnline && status!.AutoRevertAtMorning ? Win32Native.MF_CHECKED : 0u);
            var autoRevertId = isOnline
                ? RegisterAction(() => SendCommandFireAndForget(new IpcRequest(IpcCommandType.SetAutoRevert, Enabled: !status!.AutoRevertAtMorning)))
                : 0u;
            _ = Win32Native.AppendMenuW(hRootMenu, autoRevertFlags, (UIntPtr)autoRevertId, EscapeMenuText($"Auto revert ({resetTimeText})"));

            // 5. Separator + always-enabled local file/folder actions
            _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_SEPARATOR, UIntPtr.Zero, null);

            var openConfigId = RegisterAction(OpenConfigSafely);
            _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_STRING, (UIntPtr)openConfigId, "Open config");

            var openProfilesId = RegisterAction(OpenProfilesFolderSafely);
            _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_STRING, (UIntPtr)openProfilesId, "Open profiles folder");

            // 6. Separator + Start with Windows + Quit
            _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_SEPARATOR, UIntPtr.Zero, null);

            var startWithWindows = ServiceControlHelper.IsStartWithWindowsEnabled();
            var startWithWindowsFlags = Win32Native.MF_STRING
                | (startWithWindows ? Win32Native.MF_CHECKED : 0u);
            var startWithWindowsId = RegisterAction(() => ToggleStartWithWindows(!startWithWindows));
            _ = Win32Native.AppendMenuW(hRootMenu, startWithWindowsFlags, (UIntPtr)startWithWindowsId, "Start with Windows");

            var quitId = RegisterAction(QuitApplication);
            _ = Win32Native.AppendMenuW(hRootMenu, Win32Native.MF_STRING, (UIntPtr)quitId, "Quit");

            // Required by MSDN TrackPopupMenuEx docs so clicking outside dismisses the popup cleanly.
            _ = Win32Native.SetForegroundWindow(_hwnd);
            Win32Native.RefreshNativeMenuTheme();

            var selectedId = Win32Native.TrackPopupMenuEx(
                hRootMenu,
                Win32Native.TPM_RIGHTBUTTON | Win32Native.TPM_NONOTIFY | Win32Native.TPM_RETURNCMD,
                cursor.X,
                cursor.Y,
                _hwnd,
                IntPtr.Zero);

            _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_NULL, UIntPtr.Zero, IntPtr.Zero);

            if (selectedId != 0 && actions.TryGetValue(selectedId, out var selectedAction))
            {
                selectedAction();
            }
        }
        finally
        {
            if (hRootMenu != IntPtr.Zero)
            {
                // Destroying the root HMENU automatically destroys all attached MF_POPUP submenus.
                _ = Win32Native.DestroyMenu(hRootMenu);
            }

            if (prevDpiContext != IntPtr.Zero)
            {
                _ = Win32Native.SetThreadDpiAwarenessContext(prevDpiContext);
            }
        }
    }

    private static void ToggleStartWithWindows(bool enabled)
    {
        _ = Task.Run(() => _ = ServiceControlHelper.TrySetStartWithWindowsElevated(enabled));
    }

    private void QuitApplication()
    {
        _ = Task.Run(() =>
        {
            if (ServiceControlHelper.TryStopServiceElevated())
            {
                var targetHwnd = _hwnd;
                if (!_disposed && targetHwnd != IntPtr.Zero)
                {
                    _ = Win32Native.PostMessageW(targetHwnd, Win32Native.WM_CLOSE, UIntPtr.Zero, IntPtr.Zero);
                }
            }
        });
    }

    private IntPtr BuildActiveProfileSubmenu(StatusDto status, Func<Action, uint> registerAction)
    {
        var hSub = Win32Native.CreatePopupMenu();
        if (hSub == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var autoFlags = Win32Native.MF_STRING | (status.Mode == OperatingMode.Auto ? Win32Native.MF_CHECKED : 0u);
        var autoId = registerAction(() => SendCommandFireAndForget(new IpcRequest(IpcCommandType.SetAutoMode)));
        _ = Win32Native.AppendMenuW(hSub, autoFlags, (UIntPtr)autoId, "Auto");

        if (status.AvailableAllProfiles.Count > 0)
        {
            _ = Win32Native.AppendMenuW(hSub, Win32Native.MF_SEPARATOR, UIntPtr.Zero, null);

            var startIndex = 0;
            var firstProfile = status.AvailableAllProfiles[0];
            if (string.Equals(firstProfile, ProfileScanner.OffProfileKey, StringComparison.OrdinalIgnoreCase))
            {
                AppendManualProfileItem(hSub, status, firstProfile, registerAction);
                startIndex = 1;

                if (status.AvailableAllProfiles.Count > 1)
                {
                    _ = Win32Native.AppendMenuW(hSub, Win32Native.MF_SEPARATOR, UIntPtr.Zero, null);
                }
            }

            for (var i = startIndex; i < status.AvailableAllProfiles.Count; i++)
            {
                AppendManualProfileItem(hSub, status, status.AvailableAllProfiles[i], registerAction);
            }
        }

        return hSub;
    }

    private void AppendManualProfileItem(
        IntPtr hSub,
        StatusDto status,
        string profileName,
        Func<Action, uint> registerAction)
    {
        var captured = profileName;
        var isChecked = status.Mode == OperatingMode.Manual &&
                        string.Equals(status.ManualProfile, captured, StringComparison.OrdinalIgnoreCase);
        var flags = Win32Native.MF_STRING | (isChecked ? Win32Native.MF_CHECKED : 0u);
        var cmdId = registerAction(() =>
            SendCommandFireAndForget(new IpcRequest(IpcCommandType.SetManualProfile, Value: captured)));
        _ = Win32Native.AppendMenuW(hSub, flags, (UIntPtr)cmdId, EscapeMenuText(captured));
    }

    private IntPtr BuildAutoThemeSubmenu(StatusDto status, Func<Action, uint> registerAction)
    {
        var hSub = Win32Native.CreatePopupMenu();
        if (hSub == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (status.AvailableAutoThemes.Count == 0)
        {
            _ = Win32Native.AppendMenuW(hSub, Win32Native.MF_STRING | Win32Native.MF_GRAYED, UIntPtr.Zero, "(No auto themes)");
            return hSub;
        }

        foreach (var themeName in status.AvailableAutoThemes)
        {
            var captured = themeName;
            var isChecked = string.Equals(status.AutoTheme, captured, StringComparison.OrdinalIgnoreCase);
            var flags = Win32Native.MF_STRING | (isChecked ? Win32Native.MF_CHECKED : 0u);
            var cmdId = registerAction(() =>
                SendCommandFireAndForget(new IpcRequest(IpcCommandType.SetAutoTheme, Value: captured)));
            _ = Win32Native.AppendMenuW(hSub, flags, (UIntPtr)cmdId, EscapeMenuText(captured));
        }

        return hSub;
    }

    private void SendCommandFireAndForget(IpcRequest request)
    {
        _ = Task.Run(async () =>
        {
            var response = await _ipcClient.TrySendCommandAsync(request, CommandTimeout, _shutdownCts.Token).ConfigureAwait(false);
            if (response is null)
            {
                OnBackgroundStatusEvent(null);
            }
            else if (response.Status is not null)
            {
                OnBackgroundStatusEvent(response.Status);
            }
        });
    }

    private void OpenConfigSafely()
    {
        var trustedDataDir = AmbientPaths.GetTrustedDataDirectory();
        var candidateConfigPath = _currentStatus?.ConfigPath ?? AmbientPaths.GetConfigPath(trustedDataDir);

        // Hard requirement: full path must resolve strictly to config.json inside C:\ProgramData\SunSyncRGB\ and exist.
        if (!PathGuards.TryValidateConfigFile(candidateConfigPath, trustedDataDir, out var verifiedConfigPath))
        {
            return;
        }

        try
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = verifiedConfigPath,
                    UseShellExecute = true
                });
                return;
            }
            catch (Win32Exception)
            {
                // Fallback to Notepad if .json has no associated default open verb.
            }

            var notepadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
            if (!File.Exists(notepadPath))
            {
                notepadPath = "notepad.exe";
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = notepadPath,
                Arguments = $"\"{verifiedConfigPath}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors to keep tray completely non-intrusive.
        }
    }

    private void OpenProfilesFolderSafely()
    {
        var candidateProfilesDir = _currentStatus?.ProfilesDirectory ?? ReadFallbackProfilesDirectory();

        // Hard requirement: local existing directory only (Directory.Exists), opened explicitly via explorer.exe.
        if (!PathGuards.TryValidateLocalDirectory(candidateProfilesDir, out var verifiedProfilesDir))
        {
            return;
        }

        try
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
            {
                explorerPath = "explorer.exe";
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = explorerPath,
                Arguments = $"\"{verifiedProfilesDir}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    private void AddOrUpdateTrayIcon(bool add)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var hIcon = _iconCache.GetIconForStatus(_currentStatus, _iconSize, _lightTaskbar);
        var tip = TooltipFormatter.Format(_currentStatus);

        var nid = new Win32Native.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = Win32Native.NIF_MESSAGE | Win32Native.NIF_ICON | Win32Native.NIF_TIP,
            uCallbackMessage = WM_TRAY_CALLBACK,
            hIcon = hIcon,
            szTip = tip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

        var command = add ? Win32Native.NIM_ADD : Win32Native.NIM_MODIFY;
        if (Win32Native.Shell_NotifyIconW(command, ref nid))
        {
            _iconAdded = true;
        }
        else if (!add)
        {
            // If modify failed (e.g. taskbar wasn't ready yet at login), fall back to NIM_ADD.
            if (Win32Native.Shell_NotifyIconW(Win32Native.NIM_ADD, ref nid))
            {
                _iconAdded = true;
            }
        }
    }

    private void RemoveTrayIcon()
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var nid = new Win32Native.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

        _ = Win32Native.Shell_NotifyIconW(Win32Native.NIM_DELETE, ref nid);
        _iconAdded = false;
    }

    private bool RefreshVisualMetrics()
    {
        var newSize = Win32Native.GetTrayIconPixelSize(_hwnd);
        var newLight = IsSystemUsingLightTaskbar();
        if (newSize != _iconSize || newLight != _lightTaskbar)
        {
            _iconSize = newSize;
            _lightTaskbar = newLight;
            return true;
        }
        return false;
    }

    private static bool IsSystemUsingLightTaskbar()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme",
                0);

            return value is int intVal && intVal != 0;
        }
        catch
        {
            return false; // Default to dark taskbar palette on Windows 11.
        }
    }

    private static string EscapeMenuText(string text) => text.Replace("&", "&&", StringComparison.Ordinal);

    private static string ReadFallbackAutoRevertTime()
    {
        try
        {
            var trustedDataDir = AmbientPaths.GetTrustedDataDirectory();
            var candidatePath = AmbientPaths.GetConfigPath(trustedDataDir);
            if (!PathGuards.TryValidateConfigFile(candidatePath, trustedDataDir, out var verifiedPath))
            {
                return "05:00";
            }

            var cfg = AppConfig.LoadFromFile(verifiedPath);
            return cfg.Schedule.AutoRevertTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        catch
        {
            return "05:00";
        }
    }

    private static string ReadFallbackProfilesDirectory()
    {
        try
        {
            var trustedDataDir = AmbientPaths.GetTrustedDataDirectory();
            var candidatePath = AmbientPaths.GetConfigPath(trustedDataDir);
            if (PathGuards.TryValidateConfigFile(candidatePath, trustedDataDir, out var verifiedPath))
            {
                var cfg = AppConfig.LoadFromFile(verifiedPath);
                if (!string.IsNullOrWhiteSpace(cfg.OpenRgb.ProfilesDirectory))
                {
                    return cfg.OpenRgb.ProfilesDirectory;
                }
            }
        }
        catch
        {
            // Fall through to default.
        }

        return AmbientPaths.DefaultWindowsProfilesDirectory;
    }

    private void CleanupNativeResources()
    {
        RemoveTrayIcon();

        if (_hwnd != IntPtr.Zero)
        {
            _ = Win32Native.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_hInstance != IntPtr.Zero)
        {
            _ = Win32Native.UnregisterClassW(WindowClassName, _hInstance);
            _hInstance = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _shutdownCts.Cancel();
        CleanupNativeResources();
        _iconCache.Dispose();
        _shutdownCts.Dispose();
    }
}
