using System.Xml.Linq;

namespace EnhancedSnap.Core.Tests;

public class WindowsCompatibilityTests
{
    [Fact]
    public void Runtime_and_msi_share_the_Windows_10_preview_floor()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "EnhancedSnap.slnx")))
        {
            directory = directory.Parent ?? throw new DirectoryNotFoundException("EnhancedSnap.slnx not found");
        }

        var props = XDocument.Load(Path.Combine(directory.FullName, "Directory.Build.props"));
        var msi = XDocument.Load(Path.Combine(directory.FullName, "installer", "Package.wxs"));
        const int floor = 17763;
        Assert.Equal(floor, AppInfo.MinimumWindowsBuild);
        Assert.True(AppInfo.FirstWindows11Build > floor);
        Assert.Equal($"10.0.{floor}.0", props.Descendants("SupportedOSPlatformVersion").Single().Value);
        Assert.Equal($"10.0.{floor}.0", props.Descendants("TargetPlatformMinVersion").Single().Value);
        var launch = msi.Descendants().Single(e => e.Name.LocalName == "Launch");
        Assert.EndsWith($"WINBUILD >= {floor}", launch.Attribute("Condition")?.Value);
        var search = msi.Descendants().Single(e => e.Name.LocalName == "RegistrySearch" && (string?)e.Attribute("Id") == "WindowsBuildSearch");
        Assert.Equal("always64", (string?)search.Attribute("Bitness"));
        Assert.Equal("CurrentBuildNumber", (string?)search.Attribute("Name"));
        Assert.Equal("raw", (string?)search.Attribute("Type"));
        foreach (string sequenceName in new[] { "InstallUISequence", "InstallExecuteSequence" })
        {
            var sequence = msi.Descendants().Single(e => e.Name.LocalName == sequenceName);
            Assert.Equal("AppSearch", (string?)sequence.Elements().Single(e => e.Name.LocalName == "LaunchConditions").Attribute("After"));
        }
    }
}
