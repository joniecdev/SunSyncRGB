using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.State;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class ProfileScannerTests
{
    [Fact]
    public void AcceptsTwoTierAndThreeTierThemes_RejectsMissingLightOrDark_PinsOff_AndPreservesOriginalCase()
    {
        var files = new[]
        {
            @"C:\profiles\Zebra_light.orp",
            @"C:\profiles\Zebra_mid.orp",
            @"C:\profiles\Zebra_dark.orp",
            @"C:\profiles\TwoTier_light.orp",
            @"C:\profiles\TwoTier_dark.orp",
            @"C:\profiles\MissingDark_light.orp",
            @"C:\profiles\MissingDark_mid.orp",
            @"C:\profiles\MissingLight_mid.orp",
            @"C:\profiles\MissingLight_dark.orp",
            @"C:\profiles\OnlyMid_mid.json",
            @"C:\profiles\Abyss_Light.json",
            @"C:\profiles\Abyss_mid.orp",
            @"C:\profiles\Abyss_DARK.orp",
            @"C:\profiles\Cinema_dark.orp",
            @"C:\profiles\off.orp",
            @"C:\profiles\readme.txt",
            @"C:\profiles\backup.orp.bak"
        };

        var catalog = ProfileScanner.ScanFilePaths(files);

        // Abyss (3-tier), TwoTier (2-tier _light + _dark), and Zebra (3-tier) are valid auto themes
        Assert.Equal(["Abyss", "TwoTier", "Zebra"], catalog.AutoThemeNames);

        // 3-tier theme preserves exact filename casing per tier
        Assert.True(catalog.TryResolveTheme("abyss", out var abyss));
        Assert.True(abyss.HasMidProfile);
        Assert.Equal("Abyss_Light", abyss.GetProfileForTier(AmbientTier.Light));
        Assert.Equal("Abyss_mid", abyss.GetProfileForTier(AmbientTier.Mid));
        Assert.Equal("Abyss_DARK", abyss.GetProfileForTier(AmbientTier.Dark));

        // 2-tier theme (_light + _dark without _mid) has HasMidProfile == false and falls back Mid -> Light
        Assert.True(catalog.TryResolveTheme("twotier", out var twoTier));
        Assert.False(twoTier.HasMidProfile);
        Assert.Null(twoTier.MidProfile);
        Assert.Equal("TwoTier_light", twoTier.GetProfileForTier(AmbientTier.Light));
        Assert.Equal("TwoTier_light", twoTier.GetProfileForTier(AmbientTier.Mid));
        Assert.Equal("TwoTier_dark", twoTier.GetProfileForTier(AmbientTier.Dark));

        // OFF is pinned at index 0 with original casing ("off"), remaining profiles sorted A-Z, non-profile extensions ignored
        Assert.Equal("off", catalog.OffProfileName);
        Assert.Equal("off", catalog.AllProfiles[0]);
        Assert.Equal(
            [
                "off",
                "Abyss_DARK",
                "Abyss_Light",
                "Abyss_mid",
                "Cinema_dark",
                "MissingDark_light",
                "MissingDark_mid",
                "MissingLight_dark",
                "MissingLight_mid",
                "OnlyMid_mid",
                "TwoTier_dark",
                "TwoTier_light",
                "Zebra_dark",
                "Zebra_light",
                "Zebra_mid"
            ],
            catalog.AllProfiles);
    }

    [Fact]
    public void ScanDirectory_DeduplicatesOrpAndJsonCaseInsensitively()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openrgb_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "OFF.orp"), "");
            File.WriteAllText(Path.Combine(tempDir, "off.json"), "");
            File.WriteAllText(Path.Combine(tempDir, "Ocean_light.orp"), "");
            File.WriteAllText(Path.Combine(tempDir, "Ocean_mid.json"), "");
            File.WriteAllText(Path.Combine(tempDir, "Ocean_dark.orp"), "");

            var catalog = ProfileScanner.ScanDirectory(tempDir);

            Assert.Equal(["Ocean"], catalog.AutoThemeNames);
            Assert.Equal(["OFF", "Ocean_dark", "Ocean_light", "Ocean_mid"], catalog.AllProfiles);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
