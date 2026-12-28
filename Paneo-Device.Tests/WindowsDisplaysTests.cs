using System.Runtime.InteropServices;

namespace Paneo.Device.Tests;

public class WindowsDisplaysTests(ITestOutputHelper output)
{
    [Fact]
    public void BuildsEdidRegistryPath()
    {
        Assert.Equal(
            @"SYSTEM\CurrentControlSet\Enum\DISPLAY\DEL4123\5&2b1a&0&UID4352\Device Parameters",
            WindowsDisplays.EdidRegistryPath(@"\\?\DISPLAY#DEL4123#5&2b1a&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"));
        Assert.Null(WindowsDisplays.EdidRegistryPath("garbage"));
    }

    [Fact]
    public void DecodesSwappedManufacturerId()
    {
        // "DEL" = 0x10AC big endian, DisplayConfig reports it byte-swapped.
        Assert.Equal("DEL", WindowsDisplays.DecodeManufacturer(0xAC10));
    }

    [Fact]
    public void NamesConnectorsLikeLinux()
    {
        Assert.Equal("HDMI", WindowsDisplays.ConnectorPrefix(5));
        Assert.Equal("DP", WindowsDisplays.ConnectorPrefix(10));
        Assert.Equal("eDP", WindowsDisplays.ConnectorPrefix(11));
        Assert.Equal("Internal", WindowsDisplays.ConnectorPrefix(0x80000000));
    }

    [Fact]
    public void DetectsDisplaysOnThisMachine()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        var displays = Displays.Detect();
        foreach (var d in displays)
            output.WriteLine($"{d.Connector}: '{d.Name}' ({d.Manufacturer}) {d.WidthPx}x{d.HeightPx} px, {d.WidthMm}x{d.HeightMm} mm, {d.DiagonalInches}\", {d.Orientation}, {d.RotationDegrees}°");
        output.WriteLine($"{displays.Count} display(s)");
    }
}
