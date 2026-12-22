using SunSyncRGB.Shared.Astronomy;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class NoaaSolarCalculatorTests
{
    private const double TestLat = 52.23;
    private const double TestLon = 21.01;

    private static TimeZoneInfo GetWarsawTimeZone() =>
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    [Fact]
    public void WinterSolstice_Dec21_SunriseSunsetAndSolarPosition_AreAccurate()
    {
        var tz = GetWarsawTimeZone();
        var date = new DateOnly(2026, 12, 21);

        var sunrise = NoaaSolarCalculator.GetSunriseLocal(date, TestLat, TestLon, tz);
        Assert.NotNull(sunrise);
        Assert.Equal(TimeSpan.FromHours(1), sunrise.Value.Offset);
        Assert.InRange(sunrise.Value.TimeOfDay, new TimeSpan(7, 37, 0), new TimeSpan(7, 49, 0));

        var sunset = NoaaSolarCalculator.GetSunsetLocal(date, TestLat, TestLon, tz);
        Assert.NotNull(sunset);

        // At 52.23N, 21.01E on Dec 21, sunset is ~15:25 CET (+01:00)
        Assert.Equal(TimeSpan.FromHours(1), sunset.Value.Offset);
        Assert.Equal(2026, sunset.Value.Year);
        Assert.Equal(12, sunset.Value.Month);
        Assert.Equal(21, sunset.Value.Day);
        Assert.InRange(sunset.Value.TimeOfDay, new TimeSpan(15, 19, 0), new TimeSpan(15, 31, 0));

        // Near solar noon (~11:34 CET), sun is due South (~180 deg) at ~14.3 deg elevation
        var solarNoonApprox = new DateTimeOffset(2026, 12, 21, 11, 34, 0, TimeSpan.FromHours(1));
        var noonPos = NoaaSolarCalculator.GetSolarPosition(solarNoonApprox, TestLat, TestLon);
        Assert.InRange(noonPos.ElevationDeg, 13.8, 15.0);
        Assert.InRange(noonPos.AzimuthDeg, 178.5, 181.5);

        // Afternoon 13:30 CET: Southwest (> 180 deg), positive low winter elevation
        var afternoon = new DateTimeOffset(2026, 12, 21, 13, 30, 0, TimeSpan.FromHours(1));
        var afternoonPos = NoaaSolarCalculator.GetSolarPosition(afternoon, TestLat, TestLon);
        Assert.InRange(afternoonPos.ElevationDeg, 8.0, 12.0);
        Assert.InRange(afternoonPos.AzimuthDeg, 200.0, 215.0);
    }

    [Fact]
    public void SummerSolstice_Jun21_SunriseSunsetAndSolarPosition_AreAccurate()
    {
        var tz = GetWarsawTimeZone();
        var date = new DateOnly(2026, 6, 21);

        var sunrise = NoaaSolarCalculator.GetSunriseLocal(date, TestLat, TestLon, tz);
        Assert.NotNull(sunrise);
        Assert.Equal(TimeSpan.FromHours(2), sunrise.Value.Offset);
        Assert.InRange(sunrise.Value.TimeOfDay, new TimeSpan(4, 8, 0), new TimeSpan(4, 20, 0));

        var sunset = NoaaSolarCalculator.GetSunsetLocal(date, TestLat, TestLon, tz);
        Assert.NotNull(sunset);

        // At 52.23N, 21.01E on Jun 21, sunset is ~21:00 CEST (+02:00)
        Assert.Equal(TimeSpan.FromHours(2), sunset.Value.Offset);
        Assert.Equal(2026, sunset.Value.Year);
        Assert.Equal(6, sunset.Value.Month);
        Assert.Equal(21, sunset.Value.Day);
        Assert.InRange(sunset.Value.TimeOfDay, new TimeSpan(20, 54, 0), new TimeSpan(21, 08, 0));

        // Near solar noon (~12:37 CEST), elevation is ~61.2 deg and azimuth ~180 deg
        var solarNoonApprox = new DateTimeOffset(2026, 6, 21, 12, 37, 0, TimeSpan.FromHours(2));
        var noonPos = NoaaSolarCalculator.GetSolarPosition(solarNoonApprox, TestLat, TestLon);
        Assert.InRange(noonPos.ElevationDeg, 60.6, 61.9);
        Assert.InRange(noonPos.AzimuthDeg, 178.0, 182.0);

        // Morning 09:00 CEST: Southeast (< 170 deg), high elevation
        var morning = new DateTimeOffset(2026, 6, 21, 9, 0, 0, TimeSpan.FromHours(2));
        var morningPos = NoaaSolarCalculator.GetSolarPosition(morning, TestLat, TestLon);
        Assert.InRange(morningPos.ElevationDeg, 35.0, 45.0);
        Assert.InRange(morningPos.AzimuthDeg, 95.0, 115.0);

        // Afternoon 16:30 CEST: Southwest (inside [170, 275]), elevation well above 12 deg
        var afternoon = new DateTimeOffset(2026, 6, 21, 16, 30, 0, TimeSpan.FromHours(2));
        var afternoonPos = NoaaSolarCalculator.GetSolarPosition(afternoon, TestLat, TestLon);
        Assert.InRange(afternoonPos.ElevationDeg, 33.0, 43.0);
        Assert.InRange(afternoonPos.AzimuthDeg, 250.0, 270.0);
    }

    [Fact]
    public void PolarDayAndNight_ReturnNullSunriseAndSunset()
    {
        var tz = TimeZoneInfo.Utc;
        // Longyearbyen, Svalbard (78.22N, 15.63E)
        Assert.Null(NoaaSolarCalculator.GetSunriseLocal(new DateOnly(2026, 6, 21), 78.22, 15.63, tz));
        Assert.Null(NoaaSolarCalculator.GetSunriseLocal(new DateOnly(2026, 12, 21), 78.22, 15.63, tz));
        Assert.Null(NoaaSolarCalculator.GetSunsetLocal(new DateOnly(2026, 6, 21), 78.22, 15.63, tz));
        Assert.Null(NoaaSolarCalculator.GetSunsetLocal(new DateOnly(2026, 12, 21), 78.22, 15.63, tz));
    }

    [Fact]
    public void ToLocalDateTimeOffset_HandlesDstSpringForwardAndFallBack()
    {
        var tz = GetWarsawTimeZone();

        // 2026-03-29 02:30 does not exist in Europe/Warsaw (clocks jump 02:00 -> 03:00)
        var springInvalid = TimeZoneHelper.ToLocalDateTimeOffset(
            new DateOnly(2026, 3, 29),
            new TimeOnly(2, 30),
            tz);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 3, 30, 0, TimeSpan.FromHours(2)), springInvalid);

        // 2026-10-25 02:30 occurs twice in Europe/Warsaw (+02:00 then +01:00); must pick chronologically earlier (+02:00)
        var autumnAmbiguous = TimeZoneHelper.ToLocalDateTimeOffset(
            new DateOnly(2026, 10, 25),
            new TimeOnly(2, 30),
            tz);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(2)), autumnAmbiguous);
    }
}
