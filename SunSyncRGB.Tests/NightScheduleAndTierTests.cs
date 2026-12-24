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
    [InlineData(4, 0, true)]
    [InlineData(4, 25, false)]
    [InlineData(5, 0, false)]
    public void SummerPostMidnight_StaysDarkUntilSunrise_AndExitsAtSunrise(int hour, int minute, bool expectedDark)
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState();
        var catalog = CreateAbyssCatalog();

        // On Jun 22 in Warsaw, sunrise is ~04:14 CEST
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
    public void WinterMorning_StaysDarkPastAutoRevertTime_UntilActualSunrise()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState();
        var catalog = CreateAbyssCatalog();

        // On Dec 22 in Warsaw, AutoRevertTime is 05:00 but sunrise is ~07:43 CET
        var at0600 = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal("Abyss_dark", AmbientScheduleEngine.Evaluate(at0600, config, state, catalog, tz).TargetProfile);

        var at0730 = new DateTimeOffset(2026, 12, 22, 7, 30, 0, TimeSpan.FromHours(1));
        Assert.Equal("Abyss_dark", AmbientScheduleEngine.Evaluate(at0730, config, state, catalog, tz).TargetProfile);

        // Right after sunrise (~07:43), sun elevation is < 12 deg -> Mid
        var at0800 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal("Abyss_mid", AmbientScheduleEngine.Evaluate(at0800, config, state, catalog, tz).TargetProfile);
    }

    [Fact]
    public void PostMidnightEarliestStartTime_StartsAfterMidnight_AndEndsAtSunrise()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        config.Schedule.Night.EarliestStartTime = new TimeOnly(1, 0);
        config.Schedule.Night.SunsetOffsetMinutes = 60;
        var state = new AppState();
        var catalog = CreateAbyssCatalog();

        // 23:30 CET -> still Mid (waiting for 01:00)
        var at2330 = new DateTimeOffset(2026, 12, 21, 23, 30, 0, TimeSpan.FromHours(1));
        Assert.Equal(AmbientTier.Mid, AmbientScheduleEngine.Evaluate(at2330, config, state, catalog, tz).ActiveTier);

        // 00:45 CET -> still Mid
        var at0045 = new DateTimeOffset(2026, 12, 22, 0, 45, 0, TimeSpan.FromHours(1));
        Assert.Equal(AmbientTier.Mid, AmbientScheduleEngine.Evaluate(at0045, config, state, catalog, tz).ActiveTier);

        // 01:15 CET -> Dark
        var at0115 = new DateTimeOffset(2026, 12, 22, 1, 15, 0, TimeSpan.FromHours(1));
        Assert.Equal(AmbientTier.Dark, AmbientScheduleEngine.Evaluate(at0115, config, state, catalog, tz).ActiveTier);

        // 08:00 CET (after sunrise ~07:43) -> Mid
        var at0800 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal(AmbientTier.Mid, AmbientScheduleEngine.Evaluate(at0800, config, state, catalog, tz).ActiveTier);
    }

    [Fact]
    public void LightWindow_DefaultsToAllAzimuthsByElevation_AndSupportsDirectionalNarrowing()
    {
        var tz = GetWarsawTimeZone();
        var config = new AppConfig();
        var state = new AppState();
        var catalog = CreateAbyssCatalog();

        // Summer early morning 05:00 CEST (after ~04:14 sunrise, elevation ~5 deg < 12) -> Mid
        var earlyMorning = new DateTimeOffset(2026, 6, 21, 5, 0, 0, TimeSpan.FromHours(2));
        Assert.Equal("Abyss_mid", AmbientScheduleEngine.Evaluate(earlyMorning, config, state, catalog, tz).TargetProfile);

        // Summer morning 09:30 CEST (elevation ~42 deg >= 12, default azimuth 0..360) -> Light
        var morning = new DateTimeOffset(2026, 6, 21, 9, 30, 0, TimeSpan.FromHours(2));
        Assert.Equal("Abyss_light", AmbientScheduleEngine.Evaluate(morning, config, state, catalog, tz).TargetProfile);

        // Narrowing azimuth to Southwest (170..275) keeps 09:30 morning in Mid and 15:30 afternoon in Light
        config.Schedule.LightWindow.MinAzimuthDeg = 170.0;
        config.Schedule.LightWindow.MaxAzimuthDeg = 275.0;
        Assert.Equal("Abyss_mid", AmbientScheduleEngine.Evaluate(morning, config, state, catalog, tz).TargetProfile);

        var afternoon = new DateTimeOffset(2026, 6, 21, 15, 30, 0, TimeSpan.FromHours(2));
        Assert.Equal("Abyss_light", AmbientScheduleEngine.Evaluate(afternoon, config, state, catalog, tz).TargetProfile);
    }

    [Fact]
    public void TwoTierTheme_WithoutMid_UsesLightFromSunriseToSunset_AndDarkFromSunsetToSunrise()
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

        // Daytime morning (09:00 CET) -> Light (no Mid profile)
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

        // 2. Summer (Jun 21: sunrise ~04:14 CEST, AutoRevertTime = 05:00, sunset ~21:00 CEST)
        // Before sunrise (04:00 CEST) -> Dark
        var summerBeforeSunrise = new DateTimeOffset(2026, 6, 21, 4, 0, 0, TimeSpan.FromHours(2));
        Assert.Equal("Nord_dark", AmbientScheduleEngine.Evaluate(summerBeforeSunrise, config, state, twoTierCatalog, tz).TargetProfile);

        // Right after sunrise (04:30 CEST, even before AutoRevertTime 05:00) -> Light!
        var summerAfterSunrise = new DateTimeOffset(2026, 6, 21, 4, 30, 0, TimeSpan.FromHours(2));
        var summerDawnEval = AmbientScheduleEngine.Evaluate(summerAfterSunrise, config, state, twoTierCatalog, tz);
        Assert.Equal(AmbientTier.Light, summerDawnEval.ActiveTier);
        Assert.Equal("Nord_light", summerDawnEval.TargetProfile);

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
