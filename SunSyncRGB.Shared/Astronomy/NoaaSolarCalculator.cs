namespace SunSyncRGB.Shared.Astronomy;

public readonly record struct SolarPosition(double ElevationDeg, double AzimuthDeg);

/// <summary>
/// Offline implementation of the NOAA ESRL Global Monitoring Laboratory Solar Position, Sunrise &amp; Sunset algorithm.
/// </summary>
public static class NoaaSolarCalculator
{
    // Standard apparent sunrise/sunset zenith angle: 90 deg + 0.833 deg (atmospheric refraction 0.567 deg + solar semi-diameter 0.266 deg).
    private const double SunsetZenithDeg = 90.833;

    public static SolarPosition GetSolarPosition(DateTimeOffset localTime, double lat, double lon)
    {
        ValidateCoordinates(lat, lon);

        var utc = localTime.UtcDateTime;
        var jd = ComputeJulianDay(utc);
        var julianCentury = (jd - 2451545.0) / 36525.0;

        var (declinationDeg, equationOfTimeMinutes) = ComputeSolarCoordinates(julianCentury);

        var utcMinutes = utc.TimeOfDay.TotalMinutes;
        var trueSolarTimeMinutes = PositiveModulo(utcMinutes + equationOfTimeMinutes + (4.0 * lon), 1440.0);

        // Since trueSolarTimeMinutes is in [0, 1440), hourAngleDeg is in [-180, 180).
        var hourAngleDeg = (trueSolarTimeMinutes / 4.0) - 180.0;

        var latRad = DegreesToRadians(lat);
        var decRad = DegreesToRadians(declinationDeg);
        var haRad = DegreesToRadians(hourAngleDeg);

        var cosZenith = (Math.Sin(latRad) * Math.Sin(decRad)) +
                        (Math.Cos(latRad) * Math.Cos(decRad) * Math.Cos(haRad));
        cosZenith = Math.Clamp(cosZenith, -1.0, 1.0);

        var zenithDeg = RadiansToDegrees(Math.Acos(cosZenith));
        var geometricElevationDeg = 90.0 - zenithDeg;
        var refractionDeg = ComputeAtmosphericRefractionDeg(geometricElevationDeg);
        var apparentElevationDeg = geometricElevationDeg + refractionDeg;

        // Clockwise from North: 0 = N, 90 = E, 180 = S, 270 = W
        var azimuthRad = Math.Atan2(
            Math.Sin(haRad),
            (Math.Cos(haRad) * Math.Sin(latRad)) - (Math.Tan(decRad) * Math.Cos(latRad)));
        var azimuthDeg = PositiveModulo(RadiansToDegrees(azimuthRad) + 180.0, 360.0);

        return new SolarPosition(apparentElevationDeg, azimuthDeg);
    }

    public static DateTimeOffset? GetSunriseLocal(DateOnly date, double lat, double lon, TimeZoneInfo tz) =>
        GetSolarEventLocal(date, lat, lon, tz, isSunset: false);

    public static DateTimeOffset? GetSunsetLocal(DateOnly date, double lat, double lon, TimeZoneInfo tz) =>
        GetSolarEventLocal(date, lat, lon, tz, isSunset: true);

    private static DateTimeOffset? GetSolarEventLocal(DateOnly date, double lat, double lon, TimeZoneInfo tz, bool isSunset)
    {
        ArgumentNullException.ThrowIfNull(tz);
        ValidateCoordinates(lat, lon);

        var jdMidnightUtc = ComputeJulianDayAtZeroUtc(date.Year, date.Month, date.Day);

        // Pass 1: estimate using approximate solar noon for the given longitude.
        var approxNoonFraction = (720.0 - (4.0 * lon)) / 1440.0;
        var t0 = ((jdMidnightUtc + approxNoonFraction) - 2451545.0) / 36525.0;
        var eventMinutesPass1 = TryComputeSolarEventUtcMinutes(t0, lat, lon, isSunset);
        if (eventMinutesPass1 is null)
        {
            return null;
        }

        // Pass 2: refine solar declination & equation of time at the estimated sunrise/sunset instant.
        var t1 = ((jdMidnightUtc + (eventMinutesPass1.Value / 1440.0)) - 2451545.0) / 36525.0;
        var eventMinutesRefined = TryComputeSolarEventUtcMinutes(t1, lat, lon, isSunset);
        if (eventMinutesRefined is null)
        {
            return null;
        }

        var baseUtc = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, TimeSpan.Zero);
        var eventUtc = baseUtc.AddMinutes(eventMinutesRefined.Value);
        return TimeZoneInfo.ConvertTime(eventUtc, tz);
    }

    private static double? TryComputeSolarEventUtcMinutes(double julianCentury, double latDeg, double lonDeg, bool isSunset)
    {
        var (declinationDeg, equationOfTimeMinutes) = ComputeSolarCoordinates(julianCentury);

        var latRad = DegreesToRadians(latDeg);
        var decRad = DegreesToRadians(declinationDeg);
        var zenithRad = DegreesToRadians(SunsetZenithDeg);

        var denominator = Math.Cos(latRad) * Math.Cos(decRad);
        if (Math.Abs(denominator) < 1e-12)
        {
            return null;
        }

        var cosHourAngle = (Math.Cos(zenithRad) - (Math.Sin(latRad) * Math.Sin(decRad))) / denominator;
        if (cosHourAngle is < -1.0 or > 1.0)
        {
            // Polar day (sun never sets) or polar night (sun never rises).
            return null;
        }

        var hourAngleDeg = RadiansToDegrees(Math.Acos(cosHourAngle));
        return isSunset
            ? 720.0 + (4.0 * (hourAngleDeg - lonDeg)) - equationOfTimeMinutes
            : 720.0 - (4.0 * (hourAngleDeg + lonDeg)) - equationOfTimeMinutes;
    }

    private static (double DeclinationDeg, double EquationOfTimeMinutes) ComputeSolarCoordinates(double t)
    {
        var geomMeanLongSunDeg = PositiveModulo(
            280.46646 + (t * (36000.76983 + (t * 0.0003032))),
            360.0);

        var geomMeanAnomSunDeg = 357.52911 + (t * (35999.05029 - (0.0001537 * t)));
        var eccentEarthOrbit = 0.016708634 - (t * (0.000042037 + (0.0000001267 * t)));

        var anomRad = DegreesToRadians(geomMeanAnomSunDeg);
        var sunEqOfCtr =
            (Math.Sin(anomRad) * (1.914602 - (t * (0.004817 + (0.000014 * t))))) +
            (Math.Sin(2.0 * anomRad) * (0.019993 - (0.000101 * t))) +
            (Math.Sin(3.0 * anomRad) * 0.000289);

        var sunTrueLongDeg = geomMeanLongSunDeg + sunEqOfCtr;

        var omegaDeg = 125.04 - (1934.136 * t);
        var omegaRad = DegreesToRadians(omegaDeg);
        var sunAppLongDeg = sunTrueLongDeg - 0.00569 - (0.00478 * Math.Sin(omegaRad));

        var meanObliqEclipticDeg =
            23.0 + ((26.0 + ((21.448 - (t * (46.815 + (t * (0.00059 - (t * 0.001813)))))) / 60.0)) / 60.0);
        var obliqCorrDeg = meanObliqEclipticDeg + (0.00256 * Math.Cos(omegaRad));

        var obliqCorrRad = DegreesToRadians(obliqCorrDeg);
        var sunAppLongRad = DegreesToRadians(sunAppLongDeg);

        var sinDeclination = Math.Sin(obliqCorrRad) * Math.Sin(sunAppLongRad);
        var declinationDeg = RadiansToDegrees(Math.Asin(Math.Clamp(sinDeclination, -1.0, 1.0)));

        var varY = Math.Tan(obliqCorrRad / 2.0);
        varY *= varY;

        var l0Rad = DegreesToRadians(geomMeanLongSunDeg);
        var e = eccentEarthOrbit;

        var eqTimeRadians =
            (varY * Math.Sin(2.0 * l0Rad)) -
            (2.0 * e * Math.Sin(anomRad)) +
            (4.0 * e * varY * Math.Sin(anomRad) * Math.Cos(2.0 * l0Rad)) -
            (0.5 * varY * varY * Math.Sin(4.0 * l0Rad)) -
            (1.25 * e * e * Math.Sin(2.0 * anomRad));

        var equationOfTimeMinutes = 4.0 * RadiansToDegrees(eqTimeRadians);
        return (declinationDeg, equationOfTimeMinutes);
    }

    private static double ComputeAtmosphericRefractionDeg(double geometricElevationDeg)
    {
        if (geometricElevationDeg > 85.0)
        {
            return 0.0;
        }

        double refractionArcSeconds;
        var elevRad = DegreesToRadians(geometricElevationDeg);

        if (geometricElevationDeg > 5.0)
        {
            var tanE = Math.Tan(elevRad);
            refractionArcSeconds =
                (58.1 / tanE) -
                (0.07 / (tanE * tanE * tanE)) +
                (0.000086 / Math.Pow(tanE, 5));
        }
        else if (geometricElevationDeg > -0.575)
        {
            var e = geometricElevationDeg;
            refractionArcSeconds =
                1735.0 + (e * (-518.2 + (e * (103.4 + (e * (-12.79 + (e * 0.711)))))));
        }
        else
        {
            refractionArcSeconds = -20.772 / Math.Tan(elevRad);
        }

        return refractionArcSeconds / 3600.0;
    }

    private static double ComputeJulianDay(DateTime utc)
    {
        var jd0 = ComputeJulianDayAtZeroUtc(utc.Year, utc.Month, utc.Day);
        var dayFraction = utc.TimeOfDay.TotalSeconds / 86400.0;
        return jd0 + dayFraction;
    }

    private static double ComputeJulianDayAtZeroUtc(int year, int month, int day)
    {
        if (month <= 2)
        {
            year -= 1;
            month += 12;
        }

        var a = Math.Floor(year / 100.0);
        var b = 2.0 - a + Math.Floor(a / 4.0);

        return Math.Floor(365.25 * (year + 4716)) +
               Math.Floor(30.6001 * (month + 1)) +
               day + b - 1524.5;
    }

    private static void ValidateCoordinates(double lat, double lon)
    {
        if (double.IsNaN(lat) || double.IsInfinity(lat) || lat is < -90.0 or > 90.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lat), lat, "Latitude must be between -90 and 90 degrees.");
        }

        if (double.IsNaN(lon) || double.IsInfinity(lon) || lon is < -180.0 or > 180.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lon), lon, "Longitude must be between -180 and 180 degrees.");
        }
    }

    private static double PositiveModulo(double value, double modulus)
    {
        var remainder = value % modulus;
        return remainder < 0.0 ? remainder + modulus : remainder;
    }

    private static double DegreesToRadians(double degrees) => degrees * (Math.PI / 180.0);

    private static double RadiansToDegrees(double radians) => radians * (180.0 / Math.PI);
}
