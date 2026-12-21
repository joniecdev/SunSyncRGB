namespace SunSyncRGB.Shared.Astronomy;

public static class TimeZoneHelper
{
    /// <summary>
    /// Converts a local date and wall-clock time to a <see cref="DateTimeOffset"/> in <paramref name="tz"/>,
    /// handling DST spring-forward gaps (<c>IsInvalidTime</c>) by advancing by the active adjustment rule delta (fallback +1h)
    /// and fall-back overlaps (<c>IsAmbiguousTime</c>) by selecting the chronologically earlier occurrence.
    /// </summary>
    public static DateTimeOffset ToLocalDateTimeOffset(DateOnly date, TimeOnly time, TimeZoneInfo tz)
    {
        ArgumentNullException.ThrowIfNull(tz);

        var unspecified = date.ToDateTime(time, DateTimeKind.Unspecified);

        if (tz.IsInvalidTime(unspecified))
        {
            var delta = ResolveDaylightDelta(tz, unspecified);
            var shifted = unspecified.Add(delta);

            // Guard against unusual multi-step gaps.
            var safetySteps = 0;
            while (tz.IsInvalidTime(shifted) && safetySteps < 16)
            {
                shifted = shifted.AddMinutes(15);
                safetySteps++;
            }

            var shiftedOffset = tz.IsAmbiguousTime(shifted)
                ? SelectEarlierOffset(shifted, tz.GetAmbiguousTimeOffsets(shifted))
                : tz.GetUtcOffset(shifted);

            return new DateTimeOffset(shifted, shiftedOffset);
        }

        if (tz.IsAmbiguousTime(unspecified))
        {
            var earlierOffset = SelectEarlierOffset(unspecified, tz.GetAmbiguousTimeOffsets(unspecified));
            return new DateTimeOffset(unspecified, earlierOffset);
        }

        return new DateTimeOffset(unspecified, tz.GetUtcOffset(unspecified));
    }

    private static TimeSpan ResolveDaylightDelta(TimeZoneInfo tz, DateTime localUnspecified)
    {
        foreach (var rule in tz.GetAdjustmentRules())
        {
            if (localUnspecified.Date >= rule.DateStart.Date && localUnspecified.Date <= rule.DateEnd.Date)
            {
                if (rule.DaylightDelta > TimeSpan.Zero)
                {
                    return rule.DaylightDelta;
                }
            }
        }

        return TimeSpan.FromHours(1);
    }

    private static TimeSpan SelectEarlierOffset(DateTime unspecified, TimeSpan[] ambiguousOffsets)
    {
        // For a fixed wall-clock DateTime, UTC = unspecified - offset.
        // The chronologically earlier occurrence has the smallest UtcTicks (largest offset).
        return ambiguousOffsets
            .OrderBy(offset => new DateTimeOffset(unspecified, offset).UtcTicks)
            .First();
    }
}
