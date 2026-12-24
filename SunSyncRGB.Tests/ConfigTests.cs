using SunSyncRGB.Shared.Configuration;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class ConfigTests
{
    [Fact]
    public void DefaultAppConfig_ValidatesAndRoundTripsHhMmTimeOnlyAndWakeDefaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openrgb_cfg_{Guid.NewGuid():N}");
        var configPath = Path.Combine(tempDir, "config.json");

        try
        {
            var created = AppConfig.LoadOrCreateDefault(configPath);
            Assert.True(created.Validate().IsValid);
            Assert.Equal(3, created.OpenRgb.ResumeReapplyDelaySeconds);
            Assert.Equal(2, created.OpenRgb.ExpectedControllerCount);
            Assert.Equal(30, created.OpenRgb.ControllerWaitTimeoutSeconds);
            Assert.Equal(0.0, created.Schedule.LightWindow.MinAzimuthDeg);
            Assert.Equal(360.0, created.Schedule.LightWindow.MaxAzimuthDeg);

            var rawJson = File.ReadAllText(configPath);
            Assert.Contains("\"AutoRevertTime\": \"05:00\"", rawJson);
            Assert.DoesNotContain("\"MorningResetTime\"", rawJson);
            Assert.Contains("\"EarliestStartTime\": \"22:00\"", rawJson);
            Assert.Contains("\"ResumeReapplyDelaySeconds\": 3", rawJson);
            Assert.Contains("\"ExpectedControllerCount\": 2", rawJson);
            Assert.Contains("\"ControllerWaitTimeoutSeconds\": 30", rawJson);

            var reloaded = AppConfig.LoadFromFile(configPath);
            Assert.Equal(new TimeOnly(5, 0), reloaded.Schedule.AutoRevertTime);
            Assert.Equal(new TimeOnly(22, 0), reloaded.Schedule.Night.EarliestStartTime);
            Assert.Equal(52.23, reloaded.Location.Latitude);
            Assert.Equal(21.01, reloaded.Location.Longitude);
            Assert.Equal(3, reloaded.OpenRgb.ResumeReapplyDelaySeconds);
            Assert.Equal(2, reloaded.OpenRgb.ExpectedControllerCount);
            Assert.Equal(30, reloaded.OpenRgb.ControllerWaitTimeoutSeconds);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void LegacyMorningResetTimeJsonKey_LoadsIntoAutoRevertTime_AndIsNotReWritten()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openrgb_legacycfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var configPath = Path.Combine(tempDir, "config.json");

        try
        {
            File.WriteAllText(configPath, """
                {
                  "Schedule": {
                    "MorningResetTime": "06:30"
                  }
                }
                """);

            var loaded = AppConfig.LoadFromFile(configPath);
            Assert.Equal(new TimeOnly(6, 30), loaded.Schedule.AutoRevertTime);

            AppConfig.Save(configPath, loaded);
            var savedJson = File.ReadAllText(configPath);
            Assert.Contains("\"AutoRevertTime\": \"06:30\"", savedJson);
            Assert.DoesNotContain("\"MorningResetTime\"", savedJson);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void InvalidConfigJsonOrOutOfRangeOrUncValues_ThrowDuringLoadFromFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openrgb_badcfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var configPath = Path.Combine(tempDir, "config.json");

        try
        {
            File.WriteAllText(configPath, "{ invalid json ");
            Assert.ThrowsAny<Exception>(() => AppConfig.LoadFromFile(configPath));

            var invalidRange = new AppConfig();
            invalidRange.Location.Latitude = 140.0;
            AppConfig.Save(configPath, invalidRange);
            Assert.Throws<InvalidDataException>(() => AppConfig.LoadFromFile(configPath));

            var uncProfiles = new AppConfig();
            uncProfiles.OpenRgb.ProfilesDirectory = @"\\192.168.1.50\share\profiles";
            Assert.False(uncProfiles.Validate().IsValid);

            var badControllerCount = new AppConfig();
            badControllerCount.OpenRgb.ExpectedControllerCount = -1;
            Assert.False(badControllerCount.Validate().IsValid);

            var badControllerTimeout = new AppConfig();
            badControllerTimeout.OpenRgb.ControllerWaitTimeoutSeconds = 9999;
            Assert.False(badControllerTimeout.Validate().IsValid);

            // EarliestStartTime must be within 16:00..02:00
            var badDaytimeNightStart = new AppConfig();
            badDaytimeNightStart.Schedule.Night.EarliestStartTime = new TimeOnly(8, 0);
            Assert.False(badDaytimeNightStart.Validate().IsValid);

            badDaytimeNightStart.Schedule.Night.EarliestStartTime = new TimeOnly(2, 1);
            Assert.False(badDaytimeNightStart.Validate().IsValid);

            badDaytimeNightStart.Schedule.Night.EarliestStartTime = new TimeOnly(15, 59);
            Assert.False(badDaytimeNightStart.Validate().IsValid);

            var validPostMidnight = new AppConfig();
            validPostMidnight.Schedule.Night.EarliestStartTime = new TimeOnly(1, 30);
            Assert.True(validPostMidnight.Validate().IsValid);

            // SunsetOffsetMinutes must be within -120..360
            var badOffsetLow = new AppConfig();
            badOffsetLow.Schedule.Night.SunsetOffsetMinutes = -180;
            Assert.False(badOffsetLow.Validate().IsValid);

            var badOffsetHigh = new AppConfig();
            badOffsetHigh.Schedule.Night.SunsetOffsetMinutes = 400;
            Assert.False(badOffsetHigh.Validate().IsValid);

            // Elevation bounds must be within -90..90
            var badElevation = new AppConfig();
            badElevation.Schedule.LightWindow.MinElevationDeg = -95.0;
            Assert.False(badElevation.Validate().IsValid);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
