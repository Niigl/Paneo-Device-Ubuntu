using System.Buffers.Binary;

namespace Paneo.Device.Tests;

public class DisplaysTests
{
    /// <summary>Minimal EDID: DEL, 60x34 cm, DTD 3840x2160 @ 597x336 mm, name "DELL U2720Q".</summary>
    static byte[] SampleEdid()
    {
        var b = new byte[128];
        Edid.Header.CopyTo(b, 0);
        // "DEL": D=4, E=5, L=12
        ushort id = (4 << 10) | (5 << 5) | 12;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), id);
        b[21] = 60;
        b[22] = 34;

        // Descriptor 1: detailed timing
        var d = b.AsSpan(54, 18);
        d[0] = 0x08;
        d[1] = 0xE8; // pixel clock != 0
        d[2] = 3840 & 0xFF;
        d[4] = ((3840 >> 8) & 0x0F) << 4;
        d[5] = 2160 & 0xFF;
        d[7] = ((2160 >> 8) & 0x0F) << 4;
        d[12] = 597 & 0xFF;
        d[13] = 336 & 0xFF;
        d[14] = (((597 >> 8) & 0x0F) << 4) | ((336 >> 8) & 0x0F);

        // Descriptor 2: monitor name
        d = b.AsSpan(72, 18);
        d[3] = 0xFC;
        "DELL U2720Q\n "u8.CopyTo(d[5..]);
        return b;
    }

    [Fact]
    public void ParsesEdid()
    {
        var edid = Edid.Parse(SampleEdid())!;
        Assert.Equal("DEL", edid.Manufacturer);
        Assert.Equal("DELL U2720Q", edid.Name);
        Assert.Equal((597u, 336u), edid.SizeMm);
        Assert.Equal((3840u, 2160u), edid.NativeResolution);
    }

    [Fact]
    public void RejectsInvalidEdid()
    {
        Assert.Null(Edid.Parse(new byte[128]));
        Assert.Null(Edid.Parse([]));
    }

    [Fact]
    public void ComputesDiagonal()
    {
        Assert.Equal(27.0f, Displays.DiagonalInches(597, 336));
        Assert.Equal(0.0f, Displays.DiagonalInches(0, 336));
    }

    [Fact]
    public void ParsesModes()
    {
        Assert.Equal((1920u, 1080u), Displays.ParseMode("1920x1080"));
        Assert.Equal((1920u, 1080u), Displays.ParseMode("1920x1080i"));
        Assert.Null(Displays.ParseMode("garbage"));
    }

    [Fact]
    public void DetectsFromSysfsLayout()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"paneo-drm-test-{Guid.NewGuid():N}");
        var hdmi = Path.Combine(dir, "card0-HDMI-A-1");
        var dp = Path.Combine(dir, "card0-DP-1");
        Directory.CreateDirectory(hdmi);
        Directory.CreateDirectory(dp);
        Directory.CreateDirectory(Path.Combine(dir, "card0"));
        File.WriteAllText(Path.Combine(hdmi, "status"), "connected\n");
        File.WriteAllText(Path.Combine(hdmi, "modes"), "2560x1440\n1920x1080\n");
        File.WriteAllBytes(Path.Combine(hdmi, "edid"), SampleEdid());
        File.WriteAllText(Path.Combine(dp, "status"), "disconnected\n");

        var displays = Displays.DetectIn(dir);
        Directory.Delete(dir, recursive: true);

        var d = Assert.Single(displays);
        Assert.Equal("HDMI-A-1", d.Connector);
        Assert.Equal("DELL U2720Q", d.Name);
        Assert.Equal((2560u, 1440u), (d.WidthPx, d.HeightPx)); // preferred mode wins over EDID
        Assert.Equal((597u, 336u), (d.WidthMm, d.HeightMm));
        Assert.Equal(27.0f, d.DiagonalInches);
    }
}

public class OrientationTests
{
    [Fact]
    public void PortraitSwapsResolutionAndSize()
    {
        var edid = new Edid { Name = "27E6QC", SizeMm = (597, 336), NativeResolution = (2560, 1440) };
        var d = Displays.BuildDisplay("DP-2", edid, (2560, 1440), rotationDegrees: 90);
        Assert.Equal((1440u, 2560u), (d.WidthPx, d.HeightPx));
        Assert.Equal((336u, 597u), (d.WidthMm, d.HeightMm));
        Assert.Equal(27.0f, d.DiagonalInches);
        Assert.Equal(90u, d.RotationDegrees);
        Assert.Equal(V1.DisplayOrientation.Portrait, d.Orientation);
    }

    [Theory]
    [InlineData(0u, V1.DisplayOrientation.Landscape)]
    [InlineData(90u, V1.DisplayOrientation.Portrait)]
    [InlineData(180u, V1.DisplayOrientation.LandscapeFlipped)]
    [InlineData(270u, V1.DisplayOrientation.PortraitFlipped)]
    public void OrientationFollowsRotation(uint rotation, V1.DisplayOrientation expected)
    {
        var d = Displays.BuildDisplay("HDMI-1", null, (1920, 1080), rotation);
        Assert.Equal(expected, d.Orientation);
    }

    [Fact]
    public void UnknownRotationKeepsNativeValues()
    {
        var d = Displays.BuildDisplay("HDMI-A-1", null, (1920, 1080));
        Assert.Equal((1920u, 1080u), (d.WidthPx, d.HeightPx));
        Assert.Equal(V1.DisplayOrientation.Unknown, d.Orientation);
        Assert.Equal(0u, d.RotationDegrees);
    }

    [Fact]
    public void MapsWindowsRotation()
    {
        Assert.Equal(0u, WindowsDisplays.RotationDegrees(1));
        Assert.Equal(90u, WindowsDisplays.RotationDegrees(2));
        Assert.Equal(270u, WindowsDisplays.RotationDegrees(4));
        Assert.Null(WindowsDisplays.RotationDegrees(0));
    }
}
