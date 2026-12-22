using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.Scheduling;
using SunSyncRGB.Shared.State;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class NightScheduleAndTierTests
{
    private static TimeZoneInfo GetWarsawTimeZone() =>
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    private static ProfileCatalog CreateAbyssCatalog() =>
        ProfileScanner.ScanFilePaths(["Abyss_light.orp", "Abyss_mid.orp", "Abyss_dark.orp", "OFF.orp"]);

    [Fact]
    public void WinterNightWindow_EntersAt2200_BecauseEarliestStartDominates()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState();

        var nightStart = AmbientScheduleEngine.GetNightStart(new DateOnly(2026, 12, 21), config, tz);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 22, 0, 0, TimeSpan.FromHours(1)), nightStart);

        // At 21:59 CET (even though sun set at ~15:43), night window is NOT active -> Mid
        var before2200 = new DateTimeOffset(2026, 12, 21, 21, 59, 0, TimeSpan.FromHours(1));
        var evalBefore = AmbientScheduleEngine.EvaluateAutoTier(before2200, config, state, tz);
        Assert.Equal(AmbientTier.Mid, evalBefore.Tier);

        // At 22:00 CET -> Dark
        var at2200 = new DateTimeOffset(2026, 12, 21, 22, 0, 0, TimeSpan.FromHours(1));
        var evalAt = AmbientScheduleEngine.EvaluateAutoTier(at2200, config, state, tz);
        Assert.Equal(AmbientTier.Dark, evalAt.Tier);
        Assert.Contains("Night window >= 22:00", evalAt.ReasonDetail);
    }

    [Fact]
    public void SummerNightWindow_EntersAround2256_BecauseSunsetPlus120Dominates()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState();

        var nightStart = AmbientScheduleEngine.GetNightStart(new DateOnly(2026, 6, 21), config, tz);

        // Sunset ~21:00 + 120m = ~23:00 CEST
        Assert.InRange(
            nightStart,
            new DateTimeOffset(2026, 6, 21, 22, 54, 0, TimeSpan.FromHours(2)),
            new DateTimeOffset(2026, 6, 21, 23, 08, 0, TimeSpan.FromHours(2)));

        // At 22:30 CEST -> still Mid (not yet sunset + 120m)
        var at2230 = new DateTimeOffset(2026, 6, 21, 22, 30, 0, TimeSpan.FromHours(2));
        Assert.Equal(AmbientTier.Mid, AmbientScheduleEngine.EvaluateAutoTier(at2230, config, state, tz).Tier);

        // At 23:05 CEST -> Dark
        var at2305 = new DateTimeOffset(2026, 6, 21, 23, 5, 0, TimeSpan.FromHours(2));
        Assert.Equal(AmbientTier.Dark, AmbientScheduleEngine.EvaluateAutoTier(at2305, config, state, tz).Tier);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(2, 15, true)]
    [InlineData(4, 59, true)]
    [InlineData(5, 0, false)]
    [InlineData(5, 1, false)]
    public void PostMidnightHours_0000_To_0459_AreDark_And_0500_ExitsNight(int hour, int minute, bool expectedDark)
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState();
        var catalog = CreateAbyssCatalog();

        var time = new DateTimeOffset(2026, 6, 22, hour, minute, 0, TimeSpan.FromHours(2));
        var result = AmbientScheduleEngine.Evaluate(time, config, state, catalog, tz);

        if (expectedDark)
        {
            Assert.Equal(AmbientTier.Dark, result.ActiveTier);
            Assert.Equal("Abyss_dark", result.TargetProfile);
        }
        else
        {
            Assert.Equal(AmbientTier.Mid, result.ActiveTier);
            Assert.Equal("Abyss_mid", result.TargetProfile);
        }
    }

    [Fact]
    public void LightWindow_ActivatesLightOnlyInAfternoonSouthwestWindow()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState();
        var catalog = CreateAbyssCatalog();

        // Summer morning 09:30 CEST -> azimuth ~108 deg (< 170) -> Mid
        var morning = new DateTimeOffset(2026, 6, 21, 9, 30, 0, TimeSpan.FromHours(2));
        var morningEval = AmbientScheduleEngine.Evaluate(morning, config, state, catalog, tz);
        Assert.Equal(AmbientTier.Mid, morningEval.ActiveTier);
        Assert.Equal("Abyss_mid", morningEval.TargetProfile);

        // Summer afternoon 15:30 CEST -> azimuth ~235 deg (in 170..275), elevation ~49 deg (>= 12) -> Light
        var afternoon = new DateTimeOffset(2026, 6, 21, 15, 30, 0, TimeSpan.FromHours(2));
        var afternoonEval = AmbientScheduleEngine.Evaluate(afternoon, config, state, catalog, tz);
        Assert.Equal(AmbientTier.Light, afternoonEval.ActiveTier);
        Assert.Equal("Abyss_light", afternoonEval.TargetProfile);
    }

    [Fact]
    public void TwoTierTheme_WithoutMid_UsesLightDuringDay_AndSwitchesImmediatelyToDarkAtSunset()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState { Mode = OperatingMode.Auto, AutoTheme = "Nord" };
        var twoTierCatalog = ProfileScanner.ScanFilePaths(["Nord_light.orp", "Nord_dark.orp", "OFF.orp"]);

        // 1. Winter (Dec 21: sunrise ~07:43 CET, sunset ~15:25 CET, EarliestStartTime = 22:00)
        // Before sunrise (06:00 CET) -> Dark
        var winterBeforeSunrise = new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.FromHours(1));
        var winterPreDawnEval = AmbientScheduleEngine.Evaluate(winterBeforeSunrise, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Dark, winterPreDawnEval.ActiveTier);
        Assert.Equal("Nord_dark", winterPreDawnEval.TargetProfile);

        // Daytime morning (09:00 CET, outside LightWindow) -> Light (no Mid profile)
        var winterMorning = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.FromHours(1));
        var winterDayEval = AmbientScheduleEngine.Evaluate(winterMorning, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Light, winterDayEval.ActiveTier);
        Assert.Equal("Nord_light", winterDayEval.TargetProfile);

        // Right after winter sunset (15:40 CET, long before 22:00) -> immediately Dark!
        var winterAfterSunset = new DateTimeOffset(2026, 12, 21, 15, 40, 0, TimeSpan.FromHours(1));
        var winterEveningEval = AmbientScheduleEngine.Evaluate(winterAfterSunset, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Dark, winterEveningEval.ActiveTier);
        Assert.Equal("Nord_dark", winterEveningEval.TargetProfile);
        Assert.Contains("After sunset", winterEveningEval.Reason);

        // 2. Summer (Jun 21: sunrise ~04:14 CEST, MorningResetTime = 05:00, sunset ~21:00 CEST, Night = ~23:00)
        // Early dawn before MorningResetTime (04:30 CEST) -> stays Dark until 05:00
        var summerBeforeMorningReset = new DateTimeOffset(2026, 6, 21, 4, 30, 0, TimeSpan.FromHours(2));
        var summerEarlyEval = AmbientScheduleEngine.Evaluate(summerBeforeMorningReset, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Dark, summerEarlyEval.ActiveTier);
        Assert.Equal("Nord_dark", summerEarlyEval.TargetProfile);

        // At MorningResetTime (05:00 CEST, sun already up) -> Light
        var summerAtReset = new DateTimeOffset(2026, 6, 21, 5, 0, 0, TimeSpan.FromHours(2));
        var summerResetEval = AmbientScheduleEngine.Evaluate(summerAtReset, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Light, summerResetEval.ActiveTier);
        Assert.Equal("Nord_light", summerResetEval.TargetProfile);

        // Right after summer sunset (21:15 CEST, without waiting +120m until ~23:00) -> immediately Dark!
        var summerAfterSunset = new DateTimeOffset(2026, 6, 21, 21, 15, 0, TimeSpan.FromHours(2));
        var summerEveningEval = AmbientScheduleEngine.Evaluate(summerAfterSunset, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Dark, summerEveningEval.ActiveTier);
        Assert.Equal("Nord_dark", summerEveningEval.TargetProfile);

        // Force night during midday on a 2-tier theme -> Dark
        state.OverrideToNight = true;
        var summerNoon = new DateTimeOffset(2026, 6, 21, 12, 0, 0, TimeSpan.FromHours(2));
        var forcedEval = AmbientScheduleEngine.Evaluate(summerNoon, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Dark, forcedEval.ActiveTier);
        Assert.Equal("Nord_dark", forcedEval.TargetProfile);
    }
}
