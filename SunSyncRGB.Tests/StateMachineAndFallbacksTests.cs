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
    public void SetAutoTheme_SwitchesToAutoMode_AndClearsManualAndForceNight()
    {
        var catalog = ProfileScanner.ScanFilePaths([
            "Abyss_light.orp", "Abyss_mid.orp", "Abyss_dark.orp",
            "Nord_light.orp", "Nord_dark.orp",
            "Cinema_dark.orp"
        ]);

        var activatedAt = new DateTimeOffset(2026, 12, 21, 19, 0, 0, TimeSpan.FromHours(1));
        var manualState = new AppState
        {
            Mode = OperatingMode.Manual,
            AutoTheme = "Abyss",
            ManualProfile = "Cinema_dark",
            OverrideActivatedAt = activatedAt
        };

        var fromManual = AmbientScheduleEngine.ApplySetAutoTheme(manualState, catalog, "Nord");

        Assert.True(fromManual.Accepted);
        Assert.True(fromManual.StateMutated);
        Assert.True(fromManual.RequiresProfileReapply);
        Assert.Equal(OperatingMode.Auto, manualState.Mode);
        Assert.Null(manualState.ManualProfile);
        Assert.False(manualState.OverrideToNight);
        Assert.Null(manualState.OverrideActivatedAt);
        Assert.Equal("Nord", manualState.AutoTheme);

        // Switching from 2-tier Nord in Force night to 3-tier Abyss clears Force night so Abyss evaluates normally
        var forcedNightState = new AppState
        {
            Mode = OperatingMode.Auto,
            AutoTheme = "Nord",
            OverrideToNight = true,
            OverrideActivatedAt = activatedAt
        };

        var fromForcedNight = AmbientScheduleEngine.ApplySetAutoTheme(forcedNightState, catalog, "Abyss");

        Assert.True(fromForcedNight.Accepted);
        Assert.True(fromForcedNight.RequiresProfileReapply);
        Assert.Equal(OperatingMode.Auto, forcedNightState.Mode);
        Assert.False(forcedNightState.OverrideToNight);
        Assert.Null(forcedNightState.OverrideActivatedAt);
        Assert.Equal("Abyss", forcedNightState.AutoTheme);

        // At 19:00 CET in winter (after sunset, before 22:00), 3-tier Abyss resolves cleanly to Abyss_mid
        var tz = GetWarsawTimeZone();
        var eveningEval = AmbientScheduleEngine.Evaluate(activatedAt, new AppConfig(), forcedNightState, catalog, tz);
        Assert.Equal(AmbientTier.Mid, eveningEval.ActiveTier);
        Assert.Equal("Abyss_mid", eveningEval.TargetProfile);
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
    public void TooltipFormatter_AndVisualState_MatchSpecFormats_AndHandleOpenRgbDisconnect()
    {
        Assert.Equal("SunSyncRGB · Service offline", TooltipFormatter.Format(null));
        Assert.Equal(TrayVisualState.ServiceOffline, TrayIconRasterizer.ResolveVisualState(null));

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
            AutoRevertTime: "05:00",
            OpenRgbConnected: true,
            ConfigPath: @"C:\ProgramData\SunSyncRGB\config.json",
            ProfilesDirectory: @"C:\Program Files\OpenRGB\service_config\profiles");

        Assert.Equal("SunSyncRGB · Auto: Abyss (mid)", TooltipFormatter.Format(baseDto));
        Assert.Equal(TrayVisualState.AutoMid, TrayIconRasterizer.ResolveVisualState(baseDto));
        Assert.Equal("SunSyncRGB · Auto: Abyss (dark, forced)", TooltipFormatter.Format(baseDto with { OverrideToNight = true, ActiveTier = "dark" }));
        Assert.Equal("SunSyncRGB · Manual: OFF", TooltipFormatter.Format(baseDto with { Mode = OperatingMode.Manual, ManualProfile = "OFF" }));

        var disconnectedDto = baseDto with { OpenRgbConnected = false };
        Assert.Equal("SunSyncRGB · OpenRGB SDK disconnected", TooltipFormatter.Format(disconnectedDto));
        Assert.Equal(TrayVisualState.ServiceOffline, TrayIconRasterizer.ResolveVisualState(disconnectedDto));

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
