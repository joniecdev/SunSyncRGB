using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.State;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class ProfileScannerTests
{
    [Fact]
    public void AcceptsOnlyCompleteThreeTierThemes_PinsOff_AndPreservesOriginalCase()
    {
        var files = new[]
        {
            @"C:\profiles\Zebra_light.orp",
            @"C:\profiles\Zebra_mid.orp",
            @"C:\profiles\Zebra_dark.orp",
            @"C:\profiles\Incomplete_light.orp",
            @"C:\profiles\Incomplete_dark.orp",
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

        // Only Abyss and Zebra have all 3 tiers (_light, _mid, _dark)
        Assert.Equal(["Abyss", "Zebra"], catalog.AutoThemeNames);

        // Preserves exact filename casing per tier for OpenRGB SDK
        Assert.True(catalog.TryResolveTheme("abyss", out var abyss));
        Assert.Equal("Abyss_Light", abyss.GetProfileForTier(AmbientTier.Light));
        Assert.Equal("Abyss_mid", abyss.GetProfileForTier(AmbientTier.Mid));
        Assert.Equal("Abyss_DARK", abyss.GetProfileForTier(AmbientTier.Dark));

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
                "Incomplete_dark",
                "Incomplete_light",
                "OnlyMid_mid",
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
