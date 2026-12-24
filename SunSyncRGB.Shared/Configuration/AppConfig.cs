using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SunSyncRGB.Shared.Security;

namespace SunSyncRGB.Shared.Configuration;

public sealed class AppConfig
{
    public OpenRgbConfig OpenRgb { get; set; } = new();
    public LocationConfig Location { get; set; } = new();
    public ScheduleConfig Schedule { get; set; } = new();

    public (bool IsValid, string? Error) Validate()
    {
        if (OpenRgb is null)
        {
            return (false, "Missing 'OpenRgb' section.");
        }

        if (string.IsNullOrWhiteSpace(OpenRgb.Host))
        {
            return (false, "OpenRgb.Host must not be empty.");
        }

        if (OpenRgb.Port is < 1 or > 65535)
        {
            return (false, $"OpenRgb.Port must be between 1 and 65535 (got {OpenRgb.Port}).");
        }

        if (string.IsNullOrWhiteSpace(OpenRgb.ClientName))
        {
            return (false, "OpenRgb.ClientName must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(OpenRgb.ProfilesDirectory))
        {
            return (false, "OpenRgb.ProfilesDirectory must not be empty.");
        }

        if (!PathGuards.IsLocalAbsolutePath(OpenRgb.ProfilesDirectory))
        {
            return (false, $"OpenRgb.ProfilesDirectory must be a fully-qualified local path like 'C:\\...' (UNC/network/device paths are not allowed; got '{OpenRgb.ProfilesDirectory}').");
        }

        if (OpenRgb.ResumeReapplyDelaySeconds is < 0 or > 600)
        {
            return (false, $"OpenRgb.ResumeReapplyDelaySeconds must be between 0 and 600 (got {OpenRgb.ResumeReapplyDelaySeconds}).");
        }

        if (OpenRgb.ExpectedControllerCount is < 0 or > OpenRgbConfig.MaxExpectedControllerCount)
        {
            return (false, $"OpenRgb.ExpectedControllerCount must be between 0 and {OpenRgbConfig.MaxExpectedControllerCount} (got {OpenRgb.ExpectedControllerCount}).");
        }

        if (OpenRgb.ControllerWaitTimeoutSeconds is < 0 or > OpenRgbConfig.MaxControllerWaitTimeoutSeconds)
        {
            return (false, $"OpenRgb.ControllerWaitTimeoutSeconds must be between 0 and {OpenRgbConfig.MaxControllerWaitTimeoutSeconds} (got {OpenRgb.ControllerWaitTimeoutSeconds}).");
        }

        if (Location is null)
        {
            return (false, "Missing 'Location' section.");
        }

        if (double.IsNaN(Location.Latitude) || double.IsInfinity(Location.Latitude) || Location.Latitude is < -90.0 or > 90.0)
        {
            return (false, $"Location.Latitude must be between -90 and 90 (got {Location.Latitude}).");
        }

        if (double.IsNaN(Location.Longitude) || double.IsInfinity(Location.Longitude) || Location.Longitude is < -180.0 or > 180.0)
        {
            return (false, $"Location.Longitude must be between -180 and 180 (got {Location.Longitude}).");
        }

        if (Schedule is null)
        {
            return (false, "Missing 'Schedule' section.");
        }

        if (Schedule.CheckIntervalSeconds is < 1 or > 86400)
        {
            return (false, $"Schedule.CheckIntervalSeconds must be between 1 and 86400 (got {Schedule.CheckIntervalSeconds}).");
        }

        if (Schedule.Night is null)
        {
            return (false, "Missing 'Schedule.Night' section.");
        }

        if (!NightScheduleConfig.IsValidEarliestStartTime(Schedule.Night.EarliestStartTime))
        {
            return (false, $"Schedule.Night.EarliestStartTime must be between 16:00 and 02:00 (got {Schedule.Night.EarliestStartTime:HH:mm}).");
        }

        if (Schedule.Night.SunsetOffsetMinutes is < -120 or > 360)
        {
            return (false, $"Schedule.Night.SunsetOffsetMinutes must be between -120 and 360 (got {Schedule.Night.SunsetOffsetMinutes}).");
        }

        if (Schedule.LightWindow is null)
        {
            return (false, "Missing 'Schedule.LightWindow' section.");
        }

        var lw = Schedule.LightWindow;
        if (double.IsNaN(lw.MinElevationDeg) || double.IsNaN(lw.MaxElevationDeg) ||
            double.IsInfinity(lw.MinElevationDeg) || double.IsInfinity(lw.MaxElevationDeg) ||
            lw.MinElevationDeg < -90.0 || lw.MaxElevationDeg > 90.0 || lw.MinElevationDeg > lw.MaxElevationDeg)
        {
            return (false, "Schedule.LightWindow elevation bounds must satisfy -90 <= MinElevationDeg <= MaxElevationDeg <= 90.");
        }

        if (double.IsNaN(lw.MinAzimuthDeg) || double.IsNaN(lw.MaxAzimuthDeg) ||
            double.IsInfinity(lw.MinAzimuthDeg) || double.IsInfinity(lw.MaxAzimuthDeg) ||
            lw.MinAzimuthDeg < 0.0 || lw.MaxAzimuthDeg > 360.0 || lw.MinAzimuthDeg > lw.MaxAzimuthDeg)
        {
            return (false, "Schedule.LightWindow azimuth bounds must satisfy 0 <= MinAzimuthDeg <= MaxAzimuthDeg <= 360.");
        }

        return (true, null);
    }

    public static AppConfig LoadOrCreateDefault(string configPath, Action<string>? logInfo = null)
    {
        var directory = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (!File.Exists(configPath))
        {
            var defaultConfig = new AppConfig();
            Save(configPath, defaultConfig);
            logInfo?.Invoke($"Created default configuration at '{configPath}'.");
            return defaultConfig;
        }

        return LoadFromFile(configPath);
    }

    public static AppConfig LoadFromFile(string configPath)
    {
        var json = ReadAllTextWithSharing(configPath);
        var config = JsonSerializer.Deserialize(json, AppJson.PrettyContext.AppConfig)
            ?? throw new JsonException("Deserialized configuration was null.");

        var (isValid, error) = config.Validate();
        if (!isValid)
        {
            throw new InvalidDataException(error ?? "Configuration validation failed.");
        }

        return config;
    }

    private const long MaxConfigFileBytes = 256 * 1024;

    public static void Save(string configPath, AppConfig config)
    {
        var directory = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Refusing to write configuration into reparse-point directory '{directory}'.");
            }
        }

        if (File.Exists(configPath) && (File.GetAttributes(configPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Refusing to overwrite reparse-point configuration file '{configPath}'.");
        }

        var json = JsonSerializer.Serialize(config, AppJson.PrettyContext.AppConfig);
        File.WriteAllText(configPath, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string ReadAllTextWithSharing(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Refusing to read reparse-point configuration file '{path}'.");
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxConfigFileBytes)
        {
            throw new InvalidDataException($"Configuration file '{path}' exceeds maximum size of {MaxConfigFileBytes} bytes.");
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}

public sealed class OpenRgbConfig
{
    public const int MaxExpectedControllerCount = 256;
    public const int MaxControllerWaitTimeoutSeconds = 600;

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 6742;
    public string ClientName { get; set; } = "SunSyncRGB";
    public string ProfilesDirectory { get; set; } = AmbientPaths.DefaultWindowsProfilesDirectory;
    public int ResumeReapplyDelaySeconds { get; set; } = 3;

    /// <summary>
    /// Number of controllers OpenRGB must report (NET_PACKET_ID_REQUEST_CONTROLLER_COUNT) before a profile is loaded
    /// after boot / resume / reconnect. 0 disables the wait.
    /// </summary>
    public int ExpectedControllerCount { get; set; } = 2;

    /// <summary>
    /// Maximum time to wait for <see cref="ExpectedControllerCount"/> controllers; afterwards the profile is loaded anyway.
    /// </summary>
    public int ControllerWaitTimeoutSeconds { get; set; } = 30;
}

public sealed class LocationConfig
{
    public double Latitude { get; set; } = 52.23;
    public double Longitude { get; set; } = 21.01;
}

public sealed class ScheduleConfig
{
    private TimeOnly _autoRevertTime = new(5, 0);
    private bool _autoRevertTimeExplicitlySet;

    public int CheckIntervalSeconds { get; set; } = 30;

    public TimeOnly AutoRevertTime
    {
        get => _autoRevertTime;
        set
        {
            _autoRevertTime = value;
            _autoRevertTimeExplicitlySet = true;
        }
    }

    /// <summary>
    /// Legacy alias for configs upgraded from v1.0 / v1.1. Never written when saving new configs.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimeOnly? MorningResetTime
    {
        get => null;
        set
        {
            if (value.HasValue && !_autoRevertTimeExplicitlySet)
            {
                _autoRevertTime = value.Value;
            }
        }
    }

    public NightScheduleConfig Night { get; set; } = new();
    public LightWindowConfig LightWindow { get; set; } = new();
}

public sealed class NightScheduleConfig
{
    public static readonly TimeOnly EarliestAllowedStartTime = new(16, 0);
    public static readonly TimeOnly LatestAllowedStartTime = new(2, 0);

    public TimeOnly EarliestStartTime { get; set; } = new(22, 0);
    public int SunsetOffsetMinutes { get; set; } = 120;

    public static bool IsValidEarliestStartTime(TimeOnly time) =>
        time >= EarliestAllowedStartTime || time <= LatestAllowedStartTime;
}

public sealed class LightWindowConfig
{
    public double MinElevationDeg { get; set; } = 12.0;
    public double MaxElevationDeg { get; set; } = 90.0;
    public double MinAzimuthDeg { get; set; } = 0.0;
    public double MaxAzimuthDeg { get; set; } = 360.0;
}
