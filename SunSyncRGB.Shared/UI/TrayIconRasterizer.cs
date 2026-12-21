using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.State;

namespace SunSyncRGB.Shared.UI;

public enum TrayVisualState
{
    ServiceOffline,
    AutoLight,
    AutoMid,
    AutoDark,
    AutoForcedNight,
    ManualActive,
    ManualOff
}

/// <summary>
/// Renders minimalist Windows 11 monochrome + shape-based tray icons into a top-down 32-bit premultiplied BGRA buffer
/// using 4x4 supersampled anti-aliasing (no GDI+ / System.Drawing dependency, zero dark alpha fringes).
/// </summary>
public static class TrayIconRasterizer
{
    private const int SupersampleGrid = 4;

    public readonly record struct RgbaColor(byte R, byte G, byte B, byte A = 255);

    public static TrayVisualState ResolveVisualState(StatusDto? status)
    {
        if (status is null)
        {
            return TrayVisualState.ServiceOffline;
        }

        if (status.Mode == OperatingMode.Manual)
        {
            var isOff = string.Equals(status.ManualProfile, ProfileScanner.OffProfileKey, StringComparison.OrdinalIgnoreCase);
            return isOff ? TrayVisualState.ManualOff : TrayVisualState.ManualActive;
        }

        if (status.OverrideToNight)
        {
            return TrayVisualState.AutoForcedNight;
        }

        return status.ActiveTier?.ToLowerInvariant() switch
        {
            "light" => TrayVisualState.AutoLight,
            "dark" => TrayVisualState.AutoDark,
            _ => TrayVisualState.AutoMid
        };
    }

    /// <summary>
    /// Renders a square icon of <paramref name="size"/> x <paramref name="size"/> pixels into a top-down
    /// premultiplied BGRA byte array suitable for Win32 <c>CreateDIBSection</c> + <c>CreateIconIndirect</c>.
    /// </summary>
    public static byte[] RenderPremultipliedBgra(TrayVisualState state, int size, bool lightTaskbar)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 16);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 256);

        var palette = lightTaskbar ? Palette.ForLightTaskbar : Palette.ForDarkTaskbar;
        var buffer = new byte[size * size * 4];
        const double invGrid = 1.0 / SupersampleGrid;
        const double invSamples = 1.0 / (SupersampleGrid * SupersampleGrid);

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                double sumR = 0;
                double sumG = 0;
                double sumB = 0;
                double sumA = 0;

                for (var sy = 0; sy < SupersampleGrid; sy++)
                {
                    var py = y + ((sy + 0.5) * invGrid);
                    var ny = (py / size) * 2.0 - 1.0;

                    for (var sx = 0; sx < SupersampleGrid; sx++)
                    {
                        var px = x + ((sx + 0.5) * invGrid);
                        var nx = (px / size) * 2.0 - 1.0;

                        var sample = SampleIcon(state, nx, ny, palette);
                        if (sample.A == 0)
                        {
                            continue;
                        }

                        var alpha = sample.A / 255.0;
                        sumR += (sample.R / 255.0) * alpha;
                        sumG += (sample.G / 255.0) * alpha;
                        sumB += (sample.B / 255.0) * alpha;
                        sumA += alpha;
                    }
                }

                var offset = (y * size + x) * 4;
                if (sumA <= 0.0)
                {
                    continue;
                }

                // Values are already premultiplied in [0..1]
                var preB = ClampByte(sumB * invSamples * 255.0);
                var preG = ClampByte(sumG * invSamples * 255.0);
                var preR = ClampByte(sumR * invSamples * 255.0);
                var a = ClampByte(sumA * invSamples * 255.0);

                // Ensure strict premultiplied invariant: channel <= alpha
                buffer[offset + 0] = Math.Min(preB, a);
                buffer[offset + 1] = Math.Min(preG, a);
                buffer[offset + 2] = Math.Min(preR, a);
                buffer[offset + 3] = a;
            }
        }

        return buffer;
    }

    private static RgbaColor SampleIcon(TrayVisualState state, double nx, double ny, in Palette p)
    {
        var r = Math.Sqrt(nx * nx + ny * ny);

        switch (state)
        {
            case TrayVisualState.AutoLight:
                // ● Full luminous disc (100%)
                return r <= 0.78 ? p.Primary : default;

            case TrayVisualState.AutoMid:
                // ◐ Half-filled disc inside crisp ring (50% brightness / Windows contrast motif)
                if (r <= 0.82 && (r >= 0.62 || nx <= 0.0))
                {
                    return p.Primary;
                }
                return default;

            case TrayVisualState.AutoDark:
                // ☾ Clean, bold crescent moon
                return IsInsideCrescent(nx, ny, shiftX: 0.0, shiftY: 0.0) ? p.SoftPrimary : default;

            case TrayVisualState.AutoForcedNight:
            {
                // ☾ Crescent moon + subtle status dot in bottom-right corner with clean cutout
                var dx = nx - 0.58;
                var dy = ny - 0.58;
                var badgeDist = Math.Sqrt(dx * dx + dy * dy);
                if (badgeDist <= 0.24)
                {
                    return p.ForceNightBadge;
                }

                if (badgeDist <= 0.35)
                {
                    return default; // Clean transparent separation cutout
                }

                return IsInsideCrescent(nx, ny, shiftX: -0.06, shiftY: -0.04) ? p.Primary : default;
            }

            case TrayVisualState.ManualActive:
                // ◉ Crisp ring + large (~50% diameter) muted amber center dot
                if (r <= 0.45)
                {
                    return p.ManualAccent;
                }

                if (r >= 0.63 && r <= 0.84)
                {
                    return p.Primary;
                }

                return default;

            case TrayVisualState.ManualOff:
                // ○ Hollow muted ring (0% light)
                return r >= 0.62 && r <= 0.82 ? p.MutedRing : default;

            case TrayVisualState.ServiceOffline:
            default:
            {
                // ○ Hollow muted ring + red offline indicator dot in bottom-right corner
                var dx = nx - 0.58;
                var dy = ny - 0.58;
                var badgeDist = Math.Sqrt(dx * dx + dy * dy);
                if (badgeDist <= 0.25)
                {
                    return p.OfflineBadge;
                }

                if (badgeDist <= 0.36)
                {
                    return default; // Clean transparent cutout
                }

                return r >= 0.62 && r <= 0.82 ? p.OfflineRing : default;
            }
        }
    }

    private static bool IsInsideCrescent(double nx, double ny, double shiftX, double shiftY)
    {
        var cx = nx - shiftX;
        var cy = ny - shiftY;
        var outerDist = Math.Sqrt(cx * cx + cy * cy);
        if (outerDist > 0.80)
        {
            return false;
        }

        // Offset inner cutout circle toward top-right to carve a thick, crisp crescent moon.
        var cutDx = cx - 0.33;
        var cutDy = cy + 0.23;
        var cutDist = Math.Sqrt(cutDx * cutDx + cutDy * cutDy);
        return cutDist > 0.62;
    }

    private static byte ClampByte(double value) =>
        (byte)Math.Clamp((int)Math.Round(value), 0, 255);

    private readonly record struct Palette(
        RgbaColor Primary,
        RgbaColor SoftPrimary,
        RgbaColor MutedRing,
        RgbaColor OfflineRing,
        RgbaColor ManualAccent,
        RgbaColor ForceNightBadge,
        RgbaColor OfflineBadge)
    {
        // High-contrast light monochrome icons for Windows 11 Dark taskbar
        public static Palette ForDarkTaskbar { get; } = new(
            Primary: new RgbaColor(243, 244, 246),         // #F3F4F6
            SoftPrimary: new RgbaColor(203, 213, 225),     // #CBD5E1
            MutedRing: new RgbaColor(148, 163, 184),       // #94A3B8
            OfflineRing: new RgbaColor(100, 116, 139),     // #64748B
            ManualAccent: new RgbaColor(245, 158, 11),     // #F59E0B
            ForceNightBadge: new RgbaColor(167, 139, 250), // #A78BFA
            OfflineBadge: new RgbaColor(239, 68, 68));     // #EF4444

        // High-contrast dark charcoal icons for Windows 11 Light taskbar
        public static Palette ForLightTaskbar { get; } = new(
            Primary: new RgbaColor(31, 41, 55),            // #1F2937
            SoftPrimary: new RgbaColor(51, 65, 85),        // #334155
            MutedRing: new RgbaColor(100, 116, 139),       // #64748B
            OfflineRing: new RgbaColor(148, 163, 184),     // #94A3B8
            ManualAccent: new RgbaColor(217, 119, 6),      // #D97706
            ForceNightBadge: new RgbaColor(124, 58, 237),  // #7C3AED
            OfflineBadge: new RgbaColor(220, 38, 38));     // #DC2626
    }
}
