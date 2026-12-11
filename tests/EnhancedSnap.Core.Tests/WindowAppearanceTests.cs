using EnhancedSnap.Core.Layouts;
using EnhancedSnap.Core.Settings;

namespace EnhancedSnap.Core.Tests;

public class WindowAppearanceTests
{
    [Theory]
    [InlineData(true, false, 140)]
    [InlineData(true, true, 165)]
    [InlineData(false, false, 255)]
    [InlineData(false, true, 255)]
    public void Snap_bar_tint_respects_the_resolved_transparency_policy(bool acrylic, bool dark, int alpha) =>
        Assert.Equal((byte)alpha, SnapBarAppearance.TintAlpha(acrylic, dark));

    [Fact]
    public void Restored_size_is_dpi_independent_and_fits_new_work_area()
    {
        var saved = SettingsWindowSize.FromPhysical(1800, 1200, 144);
        Assert.Equal(new SettingsWindowSize(1200, 800), saved);
        Assert.Equal((1200, 800), saved.FitForDisplay(96, 1920, 1040));
        Assert.Equal((1800, 1200), saved.FitForDisplay(144, 2560, 1400));
        Assert.Equal((952, 652), saved.FitForDisplay(96, 1000, 700));
        Assert.Equal(SettingsWindowSize.Default, SettingsWindowSize.Parse("bogus"));
        Assert.Equal(SettingsWindowSize.Default, SettingsWindowSize.Parse("1200,0"));
        Assert.Equal(saved, SettingsWindowSize.Parse("1200,800"));
    }
}
