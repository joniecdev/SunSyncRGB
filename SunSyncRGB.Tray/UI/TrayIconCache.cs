using System.Runtime.InteropServices;
using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.UI;

namespace SunSyncRGB.Tray.UI;

/// <summary>
/// Generates and caches crisp 32-bit premultiplied ARGB Win32 <c>HICON</c> handles without System.Drawing / GDI+
/// and without leaking native icon handles. Automatically invalidates on taskbar theme or DPI changes.
/// </summary>
public sealed class TrayIconCache : IDisposable
{
    private readonly Dictionary<TrayVisualState, IntPtr> _cache = new();
    private int _cachedSize;
    private bool _cachedLightTaskbar;
    private bool _disposed;

    public IntPtr GetIconForStatus(StatusDto? status, int iconSize, bool lightTaskbar)
    {
        var visualState = TrayIconRasterizer.ResolveVisualState(status);
        return GetIcon(visualState, iconSize, lightTaskbar);
    }

    public IntPtr GetIcon(TrayVisualState state, int iconSize, bool lightTaskbar)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var clampedSize = Math.Clamp(iconSize, 16, 64);
        if (_cachedSize != clampedSize || _cachedLightTaskbar != lightTaskbar)
        {
            ClearCache();
            _cachedSize = clampedSize;
            _cachedLightTaskbar = lightTaskbar;
        }

        if (_cache.TryGetValue(state, out var cached) && cached != IntPtr.Zero)
        {
            return cached;
        }

        var created = CreateArgbIcon(state, clampedSize, lightTaskbar);
        _cache[state] = created;
        return created;
    }

    private static IntPtr CreateArgbIcon(TrayVisualState state, int size, bool lightTaskbar)
    {
        var bgraPixels = TrayIconRasterizer.RenderPremultipliedBgra(state, size, lightTaskbar);

        var header = new Win32Native.BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<Win32Native.BITMAPV5HEADER>(),
            bV5Width = size,
            bV5Height = -size, // Top-down DIB
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = Win32Native.BI_BITFIELDS,
            bV5SizeImage = (uint)bgraPixels.Length,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000,
            bV5CSType = Win32Native.LCS_sRGB
        };

        var hbmColor = Win32Native.CreateDIBSection(
            IntPtr.Zero,
            ref header,
            Win32Native.DIB_RGB_COLORS,
            out var bitsPtr,
            IntPtr.Zero,
            0);

        if (hbmColor == IntPtr.Zero || bitsPtr == IntPtr.Zero)
        {
            if (hbmColor != IntPtr.Zero)
            {
                _ = Win32Native.DeleteObject(hbmColor);
            }
            return IntPtr.Zero;
        }

        var hbmMask = IntPtr.Zero;
        try
        {
            Marshal.Copy(bgraPixels, 0, bitsPtr, bgraPixels.Length);

            // Monochrome all-zero mask lets Windows composite using the 8-bit alpha channel in hbmColor.
            hbmMask = Win32Native.CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            if (hbmMask == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var iconInfo = new Win32Native.ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hbmMask,
                hbmColor = hbmColor
            };

            return Win32Native.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            _ = Win32Native.DeleteObject(hbmColor);
            if (hbmMask != IntPtr.Zero)
            {
                _ = Win32Native.DeleteObject(hbmMask);
            }
        }
    }

    private void ClearCache()
    {
        foreach (var hIcon in _cache.Values)
        {
            if (hIcon != IntPtr.Zero)
            {
                _ = Win32Native.DestroyIcon(hIcon);
            }
        }
        _cache.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearCache();
    }
}
