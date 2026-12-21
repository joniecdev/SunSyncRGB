namespace SunSyncRGB.Shared;

public static class AmbientPaths
{
    public const string ServiceName = "SunSyncRGBService";
    public const string CommandPipeName = "SunSyncRGBIpc";
    public const string EventsPipeName = "SunSyncRGBEvents";

    public const string ConfigFileName = "config.json";
    public const string StateFileName = "state.json";
    public const string ServiceLogFileName = "service.log";

    public const string DefaultWindowsDataDirectory = @"C:\ProgramData\SunSyncRGB";
    public const string DefaultWindowsProfilesDirectory = @"C:\Program Files\OpenRGB\service_config\profiles";
    public const string DataDirectoryEnvVar = "SUNSYNCRGB_DATA_DIR";

    public static string GetDataDirectory()
    {
        var envOverride = Environment.GetEnvironmentVariable(DataDirectoryEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return envOverride.Trim();
        }

        return GetTrustedDataDirectory();
    }

    /// <summary>
    /// The machine-wide data directory (<c>%ProgramData%\SunSyncRGB</c>) WITHOUT honoring the
    /// <see cref="DataDirectoryEnvVar"/> override. Used as the trust anchor for paths handed to the Windows shell.
    /// </summary>
    public static string GetTrustedDataDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(commonAppData))
            {
                return Path.Combine(commonAppData, "SunSyncRGB");
            }
        }

        return DefaultWindowsDataDirectory;
    }

    public static string GetConfigPath(string? dataDirectory = null) =>
        Path.Combine(dataDirectory ?? GetDataDirectory(), ConfigFileName);

    public static string GetStatePath(string? dataDirectory = null) =>
        Path.Combine(dataDirectory ?? GetDataDirectory(), StateFileName);

    public static string GetLogPath(string? dataDirectory = null) =>
        Path.Combine(dataDirectory ?? GetDataDirectory(), ServiceLogFileName);
}
