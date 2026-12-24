using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.Scheduling;
using SunSyncRGB.Shared.State;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class AutoRevertTests
{
    private static TimeZoneInfo GetWarsawTimeZone() =>
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    private static ProfileCatalog CreateTestCatalog() =>
        ProfileScanner.ScanFilePaths([
            "Abyss_light.orp",
            "Abyss_mid.orp",
            "Abyss_dark.orp",
            "Cinema_dark.orp",
            "OFF.orp"
        ]);

    [Fact]
    public void ActivatedAt0200_RevertsAt0500_SameDay()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var catalog = CreateTestCatalog();
        var state = new AppState { AutoRevertAtMorning = true };

        var activatedAt = new DateTimeOffset(2026, 12, 21, 2, 0, 0, TimeSpan.FromHours(1));
        AmbientScheduleEngine.ApplySetManualProfile(state, catalog, "Cinema_dark", activatedAt);

        // At 04:59 same day -> still Manual
        var at0459 = new DateTimeOffset(2026, 12, 21, 4, 59, 59, TimeSpan.FromHours(1));
        var beforeReset = AmbientScheduleEngine.Evaluate(at0459, config, state, catalog, tz);
        Assert.False(beforeReset.AutoReverted);
        Assert.Equal(OperatingMode.Manual, state.Mode);
        Assert.Equal("Cinema_dark", beforeReset.TargetProfile);

        // At 05:00 same day -> reverts to Auto (still before Dec 21 sunrise ~07:43, so Auto selects Dark)
        var at0500 = new DateTimeOffset(2026, 12, 21, 5, 0, 0, TimeSpan.FromHours(1));
        var atReset = AmbientScheduleEngine.Evaluate(at0500, config, state, catalog, tz);
        Assert.True(atReset.AutoReverted);
        Assert.True(atReset.StateMutated);
        Assert.Equal(OperatingMode.Auto, state.Mode);
        Assert.Null(state.ManualProfile);
        Assert.False(state.OverrideToNight);
        Assert.Null(state.OverrideActivatedAt);
        Assert.Equal("Abyss_dark", atReset.TargetProfile);
    }

    [Fact]
    public void ActivatedAt1800_RevertsAt0500_NextDay()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var catalog = CreateTestCatalog();
        var state = new AppState { AutoRevertAtMorning = true };

        var activatedAt = new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.FromHours(1));
        AmbientScheduleEngine.ApplySetOverrideToNight(state, enabled: true, activatedAt);

        // At 23:30 same day -> still Forced Night
        var at2330 = new DateTimeOffset(2026, 12, 21, 23, 30, 0, TimeSpan.FromHours(1));
        var nightEval = AmbientScheduleEngine.Evaluate(at2330, config, state, catalog, tz);
        Assert.False(nightEval.AutoReverted);
        Assert.True(state.OverrideToNight);

        // At 04:59 next day -> still Forced Night
        var nextDay0459 = new DateTimeOffset(2026, 12, 22, 4, 59, 0, TimeSpan.FromHours(1));
        var preMorningEval = AmbientScheduleEngine.Evaluate(nextDay0459, config, state, catalog, tz);
        Assert.False(preMorningEval.AutoReverted);
        Assert.True(state.OverrideToNight);

        // At 05:00 next day -> reverts to Auto without override (still Dark before sunrise ~07:43, then Mid at 08:00)
        var nextDay0500 = new DateTimeOffset(2026, 12, 22, 5, 0, 0, TimeSpan.FromHours(1));
        var morningEval = AmbientScheduleEngine.Evaluate(nextDay0500, config, state, catalog, tz);
        Assert.True(morningEval.AutoReverted);
        Assert.False(state.OverrideToNight);
        Assert.Null(state.OverrideActivatedAt);
        Assert.Equal("Abyss_dark", morningEval.TargetProfile);

        var afterSunrise = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.FromHours(1));
        var postSunriseEval = AmbientScheduleEngine.Evaluate(afterSunrise, config, state, catalog, tz);
        Assert.Equal("Abyss_mid", postSunriseEval.TargetProfile);
    }

    [Fact]
    public void PcPoweredOffAcross0500_AndBootedAt1100_RevertsImmediatelyOnStartup()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var catalog = CreateTestCatalog();

        var state = new AppState
        {
            Mode = OperatingMode.Manual,
            AutoTheme = "Abyss",
            ManualProfile = "OFF",
            AutoRevertAtMorning = true,
            OverrideActivatedAt = new DateTimeOffset(2026, 12, 20, 23, 15, 0, TimeSpan.FromHours(1))
        };

        var bootTime = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.FromHours(1));
        var result = AmbientScheduleEngine.Evaluate(bootTime, config, state, catalog, tz);

        Assert.True(result.AutoReverted);
        Assert.Equal(OperatingMode.Auto, state.Mode);
        Assert.Null(state.ManualProfile);
        Assert.Null(state.OverrideActivatedAt);
        // At 11:00 CET on Dec 21 at 52.23N, 21.01E, solar noon is ~11:34 CET so elev ~14.0 (>=12) and az ~172.0 (in 170..275) -> Light
        Assert.Equal("Abyss_light", result.TargetProfile);
    }

    [Fact]
    public void ReEnablingAutoRevert_RefreshesOverrideTimestamp_PreventingImmediateReset()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var catalog = CreateTestCatalog();

        // User entered Manual mode 3 days ago with AutoRevertAtMorning = false
        var threeDaysAgo = new DateTimeOffset(2026, 12, 18, 20, 0, 0, TimeSpan.FromHours(1));
        var state = new AppState
        {
            Mode = OperatingMode.Manual,
            AutoTheme = "Abyss",
            ManualProfile = "Cinema_dark",
            AutoRevertAtMorning = false,
            OverrideActivatedAt = threeDaysAgo
        };

        // At 14:00 today, user checks "Auto revert (05:00)"
        var now = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.FromHours(1));
        AmbientScheduleEngine.ApplySetAutoRevert(state, enabled: true, now);

        Assert.True(state.AutoRevertAtMorning);
        Assert.Equal(now, state.OverrideActivatedAt);

        // Evaluating right away at 14:00 MUST NOT reset Manual mode; reset must happen tomorrow at 05:00
        var evalNow = AmbientScheduleEngine.Evaluate(now, config, state, catalog, tz);
        Assert.False(evalNow.AutoReverted);
        Assert.Equal(OperatingMode.Manual, state.Mode);
        Assert.Equal("Cinema_dark", evalNow.TargetProfile);

        var tomorrowMorning = new DateTimeOffset(2026, 12, 22, 5, 0, 0, TimeSpan.FromHours(1));
        var evalTomorrow = AmbientScheduleEngine.Evaluate(tomorrowMorning, config, state, catalog, tz);
        Assert.True(evalTomorrow.AutoReverted);
        Assert.Equal(OperatingMode.Auto, state.Mode);
    }

    [Fact]
    public void AutoRevertDisabled_PersistsManualAndForcedNightIndefinitely()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var catalog = CreateTestCatalog();

        var state = new AppState
        {
            Mode = OperatingMode.Manual,
            AutoTheme = "Abyss",
            ManualProfile = "Cinema_dark",
            AutoRevertAtMorning = false,
            OverrideActivatedAt = new DateTimeOffset(2026, 12, 1, 21, 0, 0, TimeSpan.FromHours(1))
        };

        var weeksLater = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(1));
        var result = AmbientScheduleEngine.Evaluate(weeksLater, config, state, catalog, tz);

        Assert.False(result.AutoReverted);
        Assert.Equal(OperatingMode.Manual, state.Mode);
        Assert.Equal("Cinema_dark", result.TargetProfile);
    }
}
