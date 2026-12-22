using System.Text.RegularExpressions;
using SunSyncRGB.Shared.State;

namespace SunSyncRGB.Shared.Profiles;

public sealed record AutoThemeDefinition(
    string Name,
    string LightProfile,
    string? MidProfile,
    string DarkProfile)
{
    public bool HasMidProfile => MidProfile is not null;

    public string GetProfileForTier(AmbientTier tier) => tier switch
    {
        AmbientTier.Light => LightProfile,
        AmbientTier.Mid => MidProfile ?? LightProfile,
        AmbientTier.Dark => DarkProfile,
        _ => MidProfile ?? LightProfile
    };
}

public sealed class ProfileCatalog
{
    public static ProfileCatalog Empty { get; } = new(
        [],
        null,
        [],
        new Dictionary<string, AutoThemeDefinition>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    private readonly IReadOnlyDictionary<string, AutoThemeDefinition> _themesByName;
    private readonly IReadOnlyDictionary<string, string> _profilesByName;

    public ProfileCatalog(
        IReadOnlyList<string> allProfiles,
        string? offProfileName,
        IReadOnlyList<string> autoThemeNames,
        IReadOnlyDictionary<string, AutoThemeDefinition> themesByName,
        IReadOnlyDictionary<string, string> profilesByName)
    {
        AllProfiles = allProfiles;
        OffProfileName = offProfileName;
        AutoThemeNames = autoThemeNames;
        _themesByName = themesByName;
        _profilesByName = profilesByName;
    }

    public IReadOnlyList<string> AllProfiles { get; }
    public string? OffProfileName { get; }
    public IReadOnlyList<string> AutoThemeNames { get; }

    public bool TryResolveProfile(string? profileName, out string resolvedProfileName)
    {
        if (ProfileNameValidator.IsSafeProfileName(profileName) &&
            _profilesByName.TryGetValue(profileName!, out var exact))
        {
            resolvedProfileName = exact;
            return true;
        }

        resolvedProfileName = string.Empty;
        return false;
    }

    public bool TryResolveTheme(string? themeName, out AutoThemeDefinition theme)
    {
        if (ProfileNameValidator.IsSafeProfileName(themeName) &&
            _themesByName.TryGetValue(themeName!, out var found))
        {
            theme = found;
            return true;
        }

        theme = null!;
        return false;
    }
}

public static partial class ProfileScanner
{
    public const string OffProfileKey = "OFF";

    [GeneratedRegex(@"^(?<theme>.+)_(?<tier>light|mid|dark)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TieredProfileRegex();

    public static ProfileCatalog ScanDirectory(string? profilesDirectory)
    {
        if (string.IsNullOrWhiteSpace(profilesDirectory) || !Directory.Exists(profilesDirectory))
        {
            return ProfileCatalog.Empty;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(profilesDirectory);
        }
        catch
        {
            return ProfileCatalog.Empty;
        }

        return ScanFilePaths(files);
    }

    public static ProfileCatalog ScanFilePaths(IEnumerable<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        // Sort deterministically (.orp preferred over .json when duplicate stems exist, then ordinal filename)
        var validCandidates = filePaths
            .Select(ExtractFileName)
            .Where(fileName => !string.IsNullOrWhiteSpace(fileName) && IsSupportedProfileFile(fileName))
            .OrderBy(fileName => GetExtensionPriority(Path.GetExtension(fileName)))
            .ThenBy(fileName => fileName, StringComparer.Ordinal)
            .ToList();

        var profilesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileName in validCandidates)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (ProfileNameValidator.IsSafeProfileName(stem) && !profilesByName.ContainsKey(stem))
            {
                profilesByName[stem] = stem;
            }
        }

        if (profilesByName.Count == 0)
        {
            return ProfileCatalog.Empty;
        }

        string? offProfileName = null;
        if (profilesByName.TryGetValue(OffProfileKey, out var exactOff))
        {
            offProfileName = exactOff;
        }

        var sortedOtherProfiles = profilesByName.Values
            .Where(p => !string.Equals(p, OffProfileKey, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToList();

        var allProfiles = new List<string>(profilesByName.Count);
        if (offProfileName is not null)
        {
            allProfiles.Add(offProfileName);
        }
        allProfiles.AddRange(sortedOtherProfiles);

        // Group tiered profiles: ^(?<theme>.+)_(?<tier>light|mid|dark)$
        var themeBuckets = new Dictionary<string, ThemeAccumulator>(StringComparer.OrdinalIgnoreCase);
        var regex = TieredProfileRegex();

        foreach (var profileStem in profilesByName.Values)
        {
            var match = regex.Match(profileStem);
            if (!match.Success)
            {
                continue;
            }

            var rawTheme = match.Groups["theme"].Value;
            if (!ProfileNameValidator.IsSafeProfileName(rawTheme))
            {
                continue;
            }

            var rawTier = match.Groups["tier"].Value;

            if (!themeBuckets.TryGetValue(rawTheme, out var bucket))
            {
                bucket = new ThemeAccumulator();
                themeBuckets[rawTheme] = bucket;
            }

            if (rawTier.Equals("light", StringComparison.OrdinalIgnoreCase))
            {
                bucket.LightProfile = profileStem;
                bucket.ThemeNameFromLight = rawTheme;
            }
            else if (rawTier.Equals("mid", StringComparison.OrdinalIgnoreCase))
            {
                bucket.MidProfile = profileStem;
                bucket.ThemeNameFallback ??= rawTheme;
            }
            else if (rawTier.Equals("dark", StringComparison.OrdinalIgnoreCase))
            {
                bucket.DarkProfile = profileStem;
                bucket.ThemeNameFallback ??= rawTheme;
            }
        }

        var themesByName = new Dictionary<string, AutoThemeDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var bucket in themeBuckets.Values)
        {
            if (bucket.LightProfile is not null &&
                bucket.DarkProfile is not null)
            {
                var themeName = bucket.ThemeNameFromLight ?? bucket.ThemeNameFallback!;
                themesByName[themeName] = new AutoThemeDefinition(
                    themeName,
                    bucket.LightProfile,
                    bucket.MidProfile,
                    bucket.DarkProfile);
            }
        }

        var sortedThemeNames = themesByName.Values
            .Select(t => t.Name)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(name => name, StringComparer.Ordinal)
            .ToList();

        return new ProfileCatalog(
            allProfiles,
            offProfileName,
            sortedThemeNames,
            themesByName,
            profilesByName);
    }

    public static bool IsSupportedProfileFile(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName))
        {
            return false;
        }

        var ext = Path.GetExtension(pathOrFileName);
        return ext.Equals(".orp", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractFileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        var lastSlash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return lastSlash >= 0 ? path[(lastSlash + 1)..] : path;
    }

    private static int GetExtensionPriority(string extension) =>
        extension.Equals(".orp", StringComparison.OrdinalIgnoreCase) ? 0 : 1;

    private sealed class ThemeAccumulator
    {
        public string? ThemeNameFromLight { get; set; }
        public string? ThemeNameFallback { get; set; }
        public string? LightProfile { get; set; }
        public string? MidProfile { get; set; }
        public string? DarkProfile { get; set; }
    }
}
