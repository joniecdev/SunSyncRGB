using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.Scheduling;
using SunSyncRGB.Shared.State;
using SunSyncRGB.Shared.UI;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class StateMachineAndFallbacksTests
{
    private static TimeZoneInfo GetWarsawTimeZone() =>
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    [Fact]
    public void SetAutoTheme_InManualMode_DoesNotExitManualMode()
    {
        var catalog = ProfileScanner.ScanFilePaths([
            "Abyss_light.orp", "Abyss_mid.orp", "Abyss_dark.orp",
            "Nord_light.orp", "Nord_mid.orp", "Nord_dark.orp",
            "Cinema_dark.orp"
        ]);

        var activatedAt = new DateTimeOffset(2026, 12, 21, 19, 0, 0, TimeSpan.FromHours(1));
        var state = new AppState
        {
            Mode = OperatingMode.Manual,
            AutoTheme = "Abyss",
            ManualProfile = "Cinema_dark",
            OverrideActivatedAt = activatedAt
        };

        var mutation = AmbientScheduleEngine.ApplySetAutoTheme(state, catalog, "Nord");

        Assert.True(mutation.Accepted);
        Assert.True(mutation.StateMutated);
        Assert.False(mutation.RequiresProfileReapply);
        Assert.Equal(OperatingMode.Manual, state.Mode);
        Assert.Equal("Cinema_dark", state.ManualProfile);
        Assert.Equal("Nord", state.AutoTheme);
        Assert.Equal(activatedAt, state.OverrideActivatedAt);
    }

    [Fact]
    public void SetOverrideToNight_IsIgnoredInManualMode_AndWorksInAutoMode()
    {
        var now = new DateTimeOffset(2026, 12, 21, 15, 0, 0, TimeSpan.FromHours(1));
        var manualState = new AppState
        {
            Mode = OperatingMode.Manual,
            ManualProfile = "OFF",
            OverrideToNight = false,
            OverrideActivatedAt = now.AddHours(-1)
        };

        var ignored = AmbientScheduleEngine.ApplySetOverrideToNight(manualState, enabled: true, now);
        Assert.True(ignored.Accepted);
        Assert.False(ignored.StateMutated);
        Assert.False(ignored.RequiresProfileReapply);
        Assert.False(manualState.OverrideToNight);
        Assert.Equal(OperatingMode.Manual, manualState.Mode);

        var autoState = new AppState { Mode = OperatingMode.Auto };
        var applied = AmbientScheduleEngine.ApplySetOverrideToNight(autoState, enabled: true, now);
        Assert.True(applied.Accepted);
        Assert.True(applied.StateMutated);
        Assert.True(applied.RequiresProfileReapply);
        Assert.True(autoState.OverrideToNight);
        Assert.Equal(now, autoState.OverrideActivatedAt);

        var cleared = AmbientScheduleEngine.ApplySetOverrideToNight(autoState, enabled: false, now.AddMinutes(10));
        Assert.True(cleared.StateMutated);
        Assert.False(autoState.OverrideToNight);
        Assert.Null(autoState.OverrideActivatedAt);
    }

    [Fact]
    public void MissingManualProfile_SafelyFallsBackToAutoMode()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var catalog = ProfileScanner.ScanFilePaths([
            "Abyss_light.orp", "Abyss_mid.orp", "Abyss_dark.orp"
        ]);

        var state = new AppState
        {
            Mode = OperatingMode.Manual,
            AutoTheme = "Abyss",
            ManualProfile = "DeletedProfile",
            AutoRevertAtMorning = false
        };

        var now = new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.FromHours(1));
        var eval = AmbientScheduleEngine.Evaluate(now, config, state, catalog, tz);

        Assert.True(eval.StateMutated);
        Assert.Equal(OperatingMode.Auto, state.Mode);
        Assert.Null(state.ManualProfile);
        Assert.Equal("Abyss_mid", eval.TargetProfile);
        Assert.Contains(eval.Warnings, w => w.Contains("DeletedProfile"));
    }

    [Fact]
    public void MissingAutoTheme_FallsBackToFirstAvailable_OrSkipsWhenEmpty()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var now = new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.FromHours(1));

        var catalogWithNord = ProfileScanner.ScanFilePaths([
            "Nord_light.orp", "Nord_mid.orp", "Nord_dark.orp"
        ]);

        var state = new AppState { Mode = OperatingMode.Auto, AutoTheme = "NonExistent" };
        var evalFallback = AmbientScheduleEngine.Evaluate(now, config, state, catalogWithNord, tz);

        Assert.True(evalFallback.StateMutated);
        Assert.Equal("Nord", state.AutoTheme);
        Assert.Equal("Nord_mid", evalFallback.TargetProfile);

        var emptyState = new AppState { Mode = OperatingMode.Auto, AutoTheme = "NonExistent" };
        var evalEmpty = AmbientScheduleEngine.Evaluate(now, config, emptyState, ProfileCatalog.Empty, tz);
        Assert.Null(evalEmpty.TargetProfile);
        Assert.NotEmpty(evalEmpty.Warnings);
    }

    [Fact]
    public void TooltipFormatter_MatchesSpecFormats_AndNeverExceeds63Chars()
    {
        Assert.Equal("SunSyncRGB · Service offline", TooltipFormatter.Format(null));

        var baseDto = new StatusDto(
            Mode: OperatingMode.Auto,
            ActiveProfile: "Abyss_mid",
            ActiveTier: "mid",
            AutoTheme: "Abyss",
            ManualProfile: null,
            OverrideToNight: false,
            AutoRevertAtMorning: true,
            AvailableAutoThemes: ["Abyss"],
            AvailableAllProfiles: ["OFF", "Abyss_dark", "Abyss_light", "Abyss_mid"],
            MorningResetTime: "05:00",
            OpenRgbConnected: true,
            ConfigPath: @"C:\ProgramData\SunSyncRGB\config.json",
            ProfilesDirectory: @"C:\Program Files\OpenRGB\service_config\profiles");

        Assert.Equal("SunSyncRGB · Auto: Abyss (mid)", TooltipFormatter.Format(baseDto));
        Assert.Equal("SunSyncRGB · Auto: Abyss (dark, forced)", TooltipFormatter.Format(baseDto with { OverrideToNight = true, ActiveTier = "dark" }));
        Assert.Equal("SunSyncRGB · Manual: OFF", TooltipFormatter.Format(baseDto with { Mode = OperatingMode.Manual, ManualProfile = "OFF" }));

        var veryLong = baseDto with
        {
            Mode = OperatingMode.Manual,
            ManualProfile = "ExtremelyLongCustomUserCreatedAmbientLightingProfileNameThatExceedsWinFormsLimit"
        };
        var formattedLong = TooltipFormatter.Format(veryLong);
        Assert.Equal(TooltipFormatter.MaxNotifyIconTextLength, formattedLong.Length);
        Assert.EndsWith("…", formattedLong);
    }

    [Fact]
    public void AtomicStateStore_RoundTripsStateCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openrgb_state_{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempDir, "state.json");

        try
        {
            var timestamp = new DateTimeOffset(2026, 12, 21, 20, 30, 0, TimeSpan.FromHours(1));
            var original = new AppState
            {
                Mode = OperatingMode.Manual,
                AutoTheme = "Abyss",
                ManualProfile = "Cinema_dark",
                OverrideToNight = false,
                AutoRevertAtMorning = true,
                OverrideActivatedAt = timestamp
            };

            AtomicStateStore.SaveAtomically(statePath, original);
            var loaded = AtomicStateStore.LoadOrDefault(statePath);

            Assert.Equal(OperatingMode.Manual, loaded.Mode);
            Assert.Equal("Abyss", loaded.AutoTheme);
            Assert.Equal("Cinema_dark", loaded.ManualProfile);
            Assert.False(loaded.OverrideToNight);
            Assert.True(loaded.AutoRevertAtMorning);
            Assert.Equal(timestamp, loaded.OverrideActivatedAt);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
