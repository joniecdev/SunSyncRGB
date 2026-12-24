using System.Text;
using System.Text.Json;
using SunSyncRGB.Shared.Configuration;

namespace SunSyncRGB.Shared.State;

public enum OperatingMode
{
    Auto,
    Manual
}

public enum AmbientTier
{
    Light,
    Mid,
    Dark
}

public static class AmbientTierExtensions
{
    public static string ToTierKey(this AmbientTier tier) => tier switch
    {
        AmbientTier.Light => "light",
        AmbientTier.Mid => "mid",
        AmbientTier.Dark => "dark",
        _ => "mid"
    };
}

public sealed class AppState
{
    public OperatingMode Mode { get; set; } = OperatingMode.Auto;
    public string? AutoTheme { get; set; } = "Abyss";
    public string? ManualProfile { get; set; }
    public bool OverrideToNight { get; set; }
    public bool AutoRevertAtMorning { get; set; } = true;
    public DateTimeOffset? OverrideActivatedAt { get; set; }

    public AppState Clone() => new()
    {
        Mode = Mode,
        AutoTheme = AutoTheme,
        ManualProfile = ManualProfile,
        OverrideToNight = OverrideToNight,
        AutoRevertAtMorning = AutoRevertAtMorning,
        OverrideActivatedAt = OverrideActivatedAt
    };
}

public static class AtomicStateStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const long MaxStateFileBytes = 64 * 1024;

    public static AppState LoadOrDefault(string statePath, Action<string>? logWarning = null)
    {
        if (!File.Exists(statePath))
        {
            return new AppState();
        }

        try
        {
            var attrs = File.GetAttributes(statePath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                logWarning?.Invoke($"Refusing to read state file '{statePath}' because it is a reparse point / symlink.");
                return new AppState();
            }

            using var stream = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxStateFileBytes)
            {
                logWarning?.Invoke($"State file '{statePath}' exceeds {MaxStateFileBytes} bytes; reverting to default state.");
                return new AppState();
            }

            var loaded = JsonSerializer.Deserialize(stream, AppJson.PrettyContext.AppState);
            return loaded ?? new AppState();
        }
        catch (Exception ex)
        {
            logWarning?.Invoke($"Failed to read state file '{statePath}', reverting to default state: {ex.Message}");
            return new AppState();
        }
    }

    public static void SaveAtomically(string statePath, AppState state)
    {
        var directory = Path.GetDirectoryName(statePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Refusing to write state into reparse-point directory '{directory}'.");
            }
        }

        if (File.Exists(statePath) && (File.GetAttributes(statePath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Refusing to overwrite reparse-point state file '{statePath}'.");
        }

        var tempDir = string.IsNullOrEmpty(directory) ? "." : directory;
        var tempPath = Path.Combine(tempDir, $"{Path.GetFileName(statePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            var json = JsonSerializer.Serialize(state, AppJson.PrettyContext.AppState) + Environment.NewLine;
            var bytes = Utf8NoBom.GetBytes(json);

            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, statePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp file cleanup.
            }
        }
    }
}
