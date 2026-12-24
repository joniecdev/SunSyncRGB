using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.State;

namespace SunSyncRGB.Shared.UI;

public static class TooltipFormatter
{
    public const int MaxNotifyIconTextLength = 63;

    public static string Format(StatusDto? status)
    {
        if (status is null)
        {
            return TruncateToNotifyIconLimit("SunSyncRGB · Service offline");
        }

        if (!status.OpenRgbConnected)
        {
            return TruncateToNotifyIconLimit("SunSyncRGB · OpenRGB SDK disconnected");
        }

        string raw;
        if (status.Mode == OperatingMode.Manual)
        {
            var profile = string.IsNullOrWhiteSpace(status.ManualProfile)
                ? (status.ActiveProfile ?? "?")
                : status.ManualProfile;
            raw = $"SunSyncRGB · Manual: {profile}";
        }
        else
        {
            var theme = string.IsNullOrWhiteSpace(status.AutoTheme)
                ? "(none)"
                : status.AutoTheme;

            var tierLabel = status.OverrideToNight
                ? "dark, forced"
                : (string.IsNullOrWhiteSpace(status.ActiveTier) ? "mid" : status.ActiveTier);

            raw = $"SunSyncRGB · Auto: {theme} ({tierLabel})";
        }

        return TruncateToNotifyIconLimit(raw);
    }

    public static string TruncateToNotifyIconLimit(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "SunSyncRGB";
        }

        if (text.Length <= MaxNotifyIconTextLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, MaxNotifyIconTextLength - 1), "…");
    }
}
