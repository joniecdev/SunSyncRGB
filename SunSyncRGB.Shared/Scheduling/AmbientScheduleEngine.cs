using System.Globalization;
using SunSyncRGB.Shared.Astronomy;
using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.State;

namespace SunSyncRGB.Shared.Scheduling;

public sealed record AutoTierEvaluation(
    AmbientTier Tier,
    string ReasonDetail,
    SolarPosition? SunPosition,
    DateTimeOffset? ActiveNightStart);

public sealed record ScheduleEvaluationResult(
    string? TargetProfile,
    AmbientTier? ActiveTier,
    string Reason,
    bool StateMutated,
    bool AutoReverted,
    IReadOnlyList<string> Warnings);

public sealed record CommandMutationResult(
    bool Accepted,
    string? Error,
    bool StateMutated,
    bool RequiresProfileReapply);

public static class AmbientScheduleEngine
{
    public static DateTimeOffset GetNightStart(DateOnly baseDate, AppConfig config, TimeZoneInfo tz)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tz);

        var earliest = TimeZoneHelper.ToLocalDateTimeOffset(baseDate, config.Schedule.Night.EarliestStartTime, tz);
        var sunset = NoaaSolarCalculator.GetSunsetLocal(
            baseDate,
            config.Location.Latitude,
            config.Location.Longitude,
            tz);

        if (sunset is null)
        {
            return earliest;
        }

        var sunsetPlusOffset = sunset.Value.AddMinutes(config.Schedule.Night.SunsetOffsetMinutes);
        return sunsetPlusOffset > earliest ? sunsetPlusOffset : earliest;
    }

    public static bool IsNightWindowActive(
        DateTimeOffset now,
        AppConfig config,
        TimeZoneInfo tz,
        out DateTimeOffset activeNightStart)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tz);

        var localNow = TimeZoneInfo.ConvertTime(now, tz);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var todayMorning = TimeZoneHelper.ToLocalDateTimeOffset(today, config.Schedule.MorningResetTime, tz);

        if (localNow < todayMorning)
        {
            var yesterdayNightStart = GetNightStart(today.AddDays(-1), config, tz);
            activeNightStart = yesterdayNightStart;
            return localNow >= yesterdayNightStart && localNow < todayMorning;
        }

        var todayNightStart = GetNightStart(today, config, tz);
        activeNightStart = todayNightStart;
        return localNow >= todayNightStart;
    }

    public static DateTimeOffset GetNextMorningReset(
        DateTimeOffset overrideActivatedAt,
        TimeOnly morningResetTime,
        TimeZoneInfo tz)
    {
        ArgumentNullException.ThrowIfNull(tz);

        var activatedLocal = TimeZoneInfo.ConvertTime(overrideActivatedAt, tz);
        var activatedDate = DateOnly.FromDateTime(activatedLocal.DateTime);
        var candidate = TimeZoneHelper.ToLocalDateTimeOffset(activatedDate, morningResetTime, tz);

        return candidate > activatedLocal
            ? candidate
            : TimeZoneHelper.ToLocalDateTimeOffset(activatedDate.AddDays(1), morningResetTime, tz);
    }

    public static bool TryApplyAutoRevert(
        AppState state,
        DateTimeOffset now,
        TimeOnly morningResetTime,
        TimeZoneInfo tz,
        out bool stateInitializedTimestamp)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(tz);

        stateInitializedTimestamp = false;

        var hasActiveOverride = state.Mode == OperatingMode.Manual || state.OverrideToNight;
        if (!state.AutoRevertAtMorning || !hasActiveOverride)
        {
            return false;
        }

        if (!state.OverrideActivatedAt.HasValue)
        {
            state.OverrideActivatedAt = now;
            stateInitializedTimestamp = true;
            return false;
        }

        var nextReset = GetNextMorningReset(state.OverrideActivatedAt.Value, morningResetTime, tz);
        if (now < nextReset)
        {
            return false;
        }

        state.Mode = OperatingMode.Auto;
        state.ManualProfile = null;
        state.OverrideToNight = false;
        state.OverrideActivatedAt = null;
        return true;
    }

    public static AutoTierEvaluation EvaluateAutoTier(
        DateTimeOffset now,
        AppConfig config,
        AppState state,
        TimeZoneInfo tz,
        bool hasMidTier = true)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(tz);

        if (state.OverrideToNight)
        {
            return new AutoTierEvaluation(
                AmbientTier.Dark,
                "Forced night",
                SunPosition: null,
                ActiveNightStart: null);
        }

        if (!hasMidTier)
        {
            return EvaluateTwoTierAuto(now, config, tz);
        }

        if (IsNightWindowActive(now, config, tz, out var nightStart))
        {
            var nightStartText = nightStart.ToString("HH:mm", CultureInfo.InvariantCulture);
            return new AutoTierEvaluation(
                AmbientTier.Dark,
                $"Night window >= {nightStartText}",
                SunPosition: null,
                ActiveNightStart: nightStart);
        }

        var localNow = TimeZoneInfo.ConvertTime(now, tz);
        var sun = NoaaSolarCalculator.GetSolarPosition(localNow, config.Location.Latitude, config.Location.Longitude);
        var lw = config.Schedule.LightWindow;

        var isInLightWindow =
            sun.ElevationDeg >= lw.MinElevationDeg &&
            sun.ElevationDeg <= lw.MaxElevationDeg &&
            sun.AzimuthDeg >= lw.MinAzimuthDeg &&
            sun.AzimuthDeg <= lw.MaxAzimuthDeg;

        var tier = isInLightWindow ? AmbientTier.Light : AmbientTier.Mid;
        var elevText = sun.ElevationDeg.ToString("F1", CultureInfo.InvariantCulture);
        var azText = sun.AzimuthDeg.ToString("F1", CultureInfo.InvariantCulture);

        return new AutoTierEvaluation(
            tier,
            $"Sun elev={elevText} az={azText}",
            sun,
            ActiveNightStart: null);
    }

    private static AutoTierEvaluation EvaluateTwoTierAuto(
        DateTimeOffset now,
        AppConfig config,
        TimeZoneInfo tz)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, tz);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var lat = config.Location.Latitude;
        var lon = config.Location.Longitude;
        var todayMorning = TimeZoneHelper.ToLocalDateTimeOffset(today, config.Schedule.MorningResetTime, tz);

        // Keep night active after midnight until MorningResetTime so summer early sunrises (e.g. ~04:15) do not wake the room early.
        if (localNow < todayMorning)
        {
            var yesterdaySunset = NoaaSolarCalculator.GetSunsetLocal(today.AddDays(-1), lat, lon, tz);
            if (yesterdaySunset.HasValue && localNow >= yesterdaySunset.Value)
            {
                var yesterdaySunsetText = yesterdaySunset.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
                return new AutoTierEvaluation(
                    AmbientTier.Dark,
                    $"After sunset >= {yesterdaySunsetText}",
                    SunPosition: null,
                    ActiveNightStart: yesterdaySunset.Value);
            }

            if (!yesterdaySunset.HasValue && IsNightWindowActive(now, config, tz, out var polarEarlyNightStart))
            {
                var nightStartText = polarEarlyNightStart.ToString("HH:mm", CultureInfo.InvariantCulture);
                return new AutoTierEvaluation(
                    AmbientTier.Dark,
                    $"Night window >= {nightStartText}",
                    SunPosition: null,
                    ActiveNightStart: polarEarlyNightStart);
            }
        }

        var todaySunrise = NoaaSolarCalculator.GetSunriseLocal(today, lat, lon, tz);
        var todaySunset = NoaaSolarCalculator.GetSunsetLocal(today, lat, lon, tz);

        if (todaySunrise.HasValue && todaySunset.HasValue && todaySunrise.Value < todaySunset.Value)
        {
            if (localNow >= todaySunset.Value)
            {
                var sunsetText = todaySunset.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
                return new AutoTierEvaluation(
                    AmbientTier.Dark,
                    $"After sunset >= {sunsetText}",
                    SunPosition: null,
                    ActiveNightStart: todaySunset.Value);
            }

            if (localNow < todaySunrise.Value)
            {
                var sunriseText = todaySunrise.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
                return new AutoTierEvaluation(
                    AmbientTier.Dark,
                    $"Before sunrise < {sunriseText}",
                    SunPosition: null,
                    ActiveNightStart: null);
            }

            var sunDay = NoaaSolarCalculator.GetSolarPosition(localNow, lat, lon);
            var sunriseLabel = todaySunrise.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
            var sunsetLabel = todaySunset.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
            return new AutoTierEvaluation(
                AmbientTier.Light,
                $"Daylight {sunriseLabel}..{sunsetLabel}",
                sunDay,
                ActiveNightStart: null);
        }

        // Polar day / polar night fallback when sunrise or sunset does not occur on this calendar date.
        if (IsNightWindowActive(now, config, tz, out var polarNightStart))
        {
            var polarNightText = polarNightStart.ToString("HH:mm", CultureInfo.InvariantCulture);
            return new AutoTierEvaluation(
                AmbientTier.Dark,
                $"Night window >= {polarNightText}",
                SunPosition: null,
                ActiveNightStart: polarNightStart);
        }

        var sun = NoaaSolarCalculator.GetSolarPosition(localNow, lat, lon);
        var elevText = sun.ElevationDeg.ToString("F1", CultureInfo.InvariantCulture);
        var azText = sun.AzimuthDeg.ToString("F1", CultureInfo.InvariantCulture);
        var polarTier = sun.ElevationDeg >= -0.266 ? AmbientTier.Light : AmbientTier.Dark;

        return new AutoTierEvaluation(
            polarTier,
            $"Sun elev={elevText} az={azText}",
            sun,
            ActiveNightStart: null);
    }

    public static ScheduleEvaluationResult Evaluate(
        DateTimeOffset now,
        AppConfig config,
        AppState state,
        ProfileCatalog catalog,
        TimeZoneInfo tz,
        string? triggerSource = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(tz);

        var warnings = new List<string>();
        var stateMutated = false;

        var autoReverted = TryApplyAutoRevert(
            state,
            now,
            config.Schedule.MorningResetTime,
            tz,
            out var timestampInitialized);

        if (autoReverted || timestampInitialized)
        {
            stateMutated = true;
        }

        // Validate ManualProfile existence if in Manual mode
        if (state.Mode == OperatingMode.Manual)
        {
            if (catalog.TryResolveProfile(state.ManualProfile, out var exactManualProfile))
            {
                if (!string.Equals(state.ManualProfile, exactManualProfile, StringComparison.Ordinal))
                {
                    state.ManualProfile = exactManualProfile;
                    stateMutated = true;
                }
            }
            else
            {
                warnings.Add(
                    $"Manual profile '{state.ManualProfile ?? "(null)"}' no longer exists in '{config.OpenRgb.ProfilesDirectory}'; switching safely to Auto mode.");
                state.Mode = OperatingMode.Auto;
                state.ManualProfile = null;
                state.OverrideToNight = false;
                state.OverrideActivatedAt = null;
                stateMutated = true;
            }
        }

        // Keep AutoTheme normalized / fallen back if missing
        AutoThemeDefinition? resolvedAutoTheme = null;
        if (catalog.TryResolveTheme(state.AutoTheme, out var foundTheme))
        {
            resolvedAutoTheme = foundTheme;
            if (!string.Equals(state.AutoTheme, foundTheme.Name, StringComparison.Ordinal))
            {
                state.AutoTheme = foundTheme.Name;
                stateMutated = true;
            }
        }
        else if (catalog.AutoThemeNames.Count > 0)
        {
            var fallbackName = catalog.AutoThemeNames[0];
            if (!string.IsNullOrWhiteSpace(state.AutoTheme))
            {
                warnings.Add(
                    $"AutoTheme '{state.AutoTheme}' is missing or incomplete; falling back to '{fallbackName}'.");
            }

            state.AutoTheme = fallbackName;
            stateMutated = true;
            catalog.TryResolveTheme(fallbackName, out resolvedAutoTheme);
        }
        else if (state.Mode == OperatingMode.Auto)
        {
            warnings.Add(
                $"No auto themes (*_light + *_dark, optional *_mid) found in '{config.OpenRgb.ProfilesDirectory}'; skipping OpenRGB packet.");
        }

        // Final target resolution
        if (state.Mode == OperatingMode.Manual)
        {
            var manualTarget = state.ManualProfile!;
            var prefix = string.IsNullOrWhiteSpace(triggerSource) ? "Manual" : triggerSource;
            return new ScheduleEvaluationResult(
                TargetProfile: manualTarget,
                ActiveTier: null,
                Reason: $"{prefix} -> {manualTarget}",
                StateMutated: stateMutated,
                AutoReverted: autoReverted,
                Warnings: warnings);
        }

        var hasMidTier = resolvedAutoTheme?.HasMidProfile ?? true;
        var tierEval = EvaluateAutoTier(now, config, state, tz, hasMidTier);
        if (resolvedAutoTheme is null)
        {
            return new ScheduleEvaluationResult(
                TargetProfile: null,
                ActiveTier: tierEval.Tier,
                Reason: $"{tierEval.ReasonDetail} -> (no auto theme)",
                StateMutated: stateMutated,
                AutoReverted: autoReverted,
                Warnings: warnings);
        }

        var targetProfile = resolvedAutoTheme.GetProfileForTier(tierEval.Tier);
        string reasonPrefix;
        if (autoReverted)
        {
            var resetText = config.Schedule.MorningResetTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            reasonPrefix = $"AutoRevert at {resetText} ({tierEval.ReasonDetail})";
        }
        else if (!string.IsNullOrWhiteSpace(triggerSource))
        {
            reasonPrefix = $"{triggerSource} ({tierEval.ReasonDetail})";
        }
        else
        {
            reasonPrefix = tierEval.ReasonDetail;
        }

        return new ScheduleEvaluationResult(
            TargetProfile: targetProfile,
            ActiveTier: tierEval.Tier,
            Reason: $"{reasonPrefix} -> {targetProfile}",
            StateMutated: stateMutated,
            AutoReverted: autoReverted,
            Warnings: warnings);
    }

    public static CommandMutationResult ApplySetAutoMode(AppState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        state.Mode = OperatingMode.Auto;
        state.ManualProfile = null;
        state.OverrideToNight = false;
        state.OverrideActivatedAt = null;

        return new CommandMutationResult(
            Accepted: true,
            Error: null,
            StateMutated: true,
            RequiresProfileReapply: true);
    }

    public static CommandMutationResult ApplySetManualProfile(
        AppState state,
        ProfileCatalog catalog,
        string? profileName,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(catalog);

        if (string.IsNullOrWhiteSpace(profileName))
        {
            return new CommandMutationResult(false, "Profile name cannot be empty.", false, false);
        }

        if (!ProfileNameValidator.IsSafeProfileName(profileName))
        {
            return new CommandMutationResult(
                false,
                "Profile name contains invalid or path characters.",
                false,
                false);
        }

        if (!catalog.TryResolveProfile(profileName, out var exactProfile))
        {
            return new CommandMutationResult(false, $"Profile '{profileName}' is not on the scanned profiles whitelist.", false, false);
        }

        state.Mode = OperatingMode.Manual;
        state.ManualProfile = exactProfile;
        state.OverrideToNight = false;
        state.OverrideActivatedAt = now;

        return new CommandMutationResult(
            Accepted: true,
            Error: null,
            StateMutated: true,
            RequiresProfileReapply: true);
    }

    public static CommandMutationResult ApplySetAutoTheme(
        AppState state,
        ProfileCatalog catalog,
        string? themeName)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(catalog);

        if (string.IsNullOrWhiteSpace(themeName))
        {
            return new CommandMutationResult(false, "Theme name cannot be empty.", false, false);
        }

        if (!ProfileNameValidator.IsSafeProfileName(themeName))
        {
            return new CommandMutationResult(
                false,
                "Theme name contains invalid or path characters.",
                false,
                false);
        }

        if (!catalog.TryResolveTheme(themeName, out var exactTheme))
        {
            return new CommandMutationResult(
                false,
                $"Auto theme '{themeName}' is not on the scanned themes whitelist (_light and _dark required).",
                false,
                false);
        }

        // CRITICAL: SetAutoTheme changes ONLY AutoTheme and NEVER switches Manual mode to Auto.
        state.AutoTheme = exactTheme.Name;
        var reapplyNow = state.Mode == OperatingMode.Auto;

        return new CommandMutationResult(
            Accepted: true,
            Error: null,
            StateMutated: true,
            RequiresProfileReapply: reapplyNow);
    }

    public static CommandMutationResult ApplySetOverrideToNight(
        AppState state,
        bool enabled,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);

        // Ignored in Manual mode per specification.
        if (state.Mode != OperatingMode.Auto)
        {
            return new CommandMutationResult(
                Accepted: true,
                Error: null,
                StateMutated: false,
                RequiresProfileReapply: false);
        }

        state.OverrideToNight = enabled;
        state.OverrideActivatedAt = enabled ? now : null;

        return new CommandMutationResult(
            Accepted: true,
            Error: null,
            StateMutated: true,
            RequiresProfileReapply: true);
    }

    public static CommandMutationResult ApplySetAutoRevert(
        AppState state,
        bool enabled,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);

        state.AutoRevertAtMorning = enabled;

        // CRITICAL: Refresh OverrideActivatedAt when re-enabling AutoRevert while Manual or OverrideToNight is active
        // so an old timestamp from previous days cannot trigger an immediate unintended reset.
        if (enabled && (state.Mode == OperatingMode.Manual || state.OverrideToNight))
        {
            state.OverrideActivatedAt = now;
        }

        return new CommandMutationResult(
            Accepted: true,
            Error: null,
            StateMutated: true,
            RequiresProfileReapply: false);
    }
}
