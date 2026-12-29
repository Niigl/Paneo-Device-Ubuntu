// Detects connected displays.
//
// Linux: via the kernel DRM subsystem (/sys/class/drm). Works without X11/Wayland: every
// connector (card0-HDMI-A-1, ...) exposes "status" ("connected"/"disconnected"), "modes"
// (supported modes, preferred first) and "edid" (raw EDID of the monitor), from which name
// and physical size are read.
//
// Windows: via the DisplayConfig API and the EDID stored in the registry (WindowsDisplays.cs).

using Paneo.Device.V1;

namespace Paneo.Device.Core;

public static class Displays
{
    const string DrmDir = "/sys/class/drm";

    /// <summary>
    /// Returns all currently connected displays, sorted by connector. Empty if none are
    /// connected or not detectable (e.g. containers, WSL, RDP sessions).
    /// </summary>
    public static List<ConnectedDisplay> Detect() =>
        OperatingSystem.IsWindows() ? WindowsDisplays.Detect() : DetectIn(DrmDir);

    internal static List<ConnectedDisplay> DetectIn(string drmDir)
    {
        var displays = new List<ConnectedDisplay>();
        IEnumerable<string> entries;
        try
        {
            if (!Directory.Exists(drmDir))
                return displays;
            entries = Directory.EnumerateFileSystemEntries(drmDir).ToList();
        }
        catch
        {
            return displays;
        }

        foreach (var path in entries)
        {
            // Connectors look like "card0-HDMI-A-1"; "card0" / "renderD128" are devices.
            var dirName = Path.GetFileName(path);
            var dash = dirName.IndexOf('-');
            if (dash < 0)
                continue;
            var connector = dirName[(dash + 1)..];

            string status;
            try
            {
                status = File.ReadAllText(Path.Combine(path, "status"));
            }
            catch
            {
                continue;
            }
            if (status.Trim() != "connected")
                continue;

            Edid? edid = null;
            try
            {
                edid = Edid.Parse(File.ReadAllBytes(Path.Combine(path, "edid")));
            }
            catch
            {
                // no EDID
            }

            (uint, uint)? preferredMode = null;
            try
            {
                var first = File.ReadLines(Path.Combine(path, "modes")).FirstOrDefault();
                if (first is not null)
                    preferredMode = ParseMode(first);
            }
            catch
            {
                // no modes
            }

            displays.Add(BuildDisplay(connector, edid, preferredMode));
        }

        displays.Sort((a, b) => string.CompareOrdinal(a.Connector, b.Connector));
        return displays;
    }

    /// <param name="rotationDegrees">
    /// Rotation configured in the OS (0/90/180/270), null if unknown. For 90/270 the
    /// resolution and physical size are swapped, so they describe the screen as shown.
    /// </param>
    internal static ConnectedDisplay BuildDisplay(string connector, Edid? edid, (uint W, uint H)? preferredMode, uint? rotationDegrees = null)
    {
        edid ??= new Edid();
        var (widthPx, heightPx) = preferredMode ?? edid.NativeResolution ?? (0, 0);
        var (widthMm, heightMm) = edid.SizeMm ?? (0, 0);

        var sideways = rotationDegrees is 90 or 270;
        if (sideways)
        {
            (widthPx, heightPx) = (heightPx, widthPx);
            (widthMm, heightMm) = (heightMm, widthMm);
        }

        return new ConnectedDisplay
        {
            Connector = connector,
            Name = edid.Name ?? "",
            Manufacturer = edid.Manufacturer ?? "",
            WidthPx = widthPx,
            HeightPx = heightPx,
            WidthMm = widthMm,
            HeightMm = heightMm,
            DiagonalInches = DiagonalInches(widthMm, heightMm),
            RotationDegrees = rotationDegrees ?? 0,
            Orientation = OrientationOf(widthPx, heightPx, widthMm, heightMm, rotationDegrees),
        };
    }

    /// <summary>
    /// Orientation as shown on screen: portrait if taller than wide (after rotation),
    /// "flipped" for 180/270 degrees (like Windows' "Landscape/Portrait (flipped)").
    /// </summary>
    internal static DisplayOrientation OrientationOf(uint widthPx, uint heightPx, uint widthMm, uint heightMm, uint? rotationDegrees)
    {
        if (rotationDegrees is null)
            return DisplayOrientation.Unknown;

        bool portrait;
        if (widthPx > 0 && heightPx > 0)
            portrait = heightPx > widthPx;
        else if (widthMm > 0 && heightMm > 0)
            portrait = heightMm > widthMm;
        else
            portrait = rotationDegrees is 90 or 270; // assume a landscape panel

        var flipped = rotationDegrees is 180 or 270;
        return (portrait, flipped) switch
        {
            (false, false) => DisplayOrientation.Landscape,
            (true, false) => DisplayOrientation.Portrait,
            (false, true) => DisplayOrientation.LandscapeFlipped,
            (true, true) => DisplayOrientation.PortraitFlipped,
        };
    }

    /// <summary>"1920x1080" (optionally followed by "i" for interlaced) -> (1920, 1080)</summary>
    internal static (uint, uint)? ParseMode(string line)
    {
        var parts = line.Trim().Split('x', 2);
        if (parts.Length != 2)
            return null;
        var h = new string(parts[1].TakeWhile(char.IsAsciiDigit).ToArray());
        return uint.TryParse(parts[0], out var width) && uint.TryParse(h, out var height) ? (width, height) : null;
    }

    internal static float DiagonalInches(uint widthMm, uint heightMm)
    {
        if (widthMm == 0 || heightMm == 0)
            return 0;
        var d = Math.Sqrt((double)widthMm * widthMm + (double)heightMm * heightMm) / 25.4;
        return (float)(Math.Round(d * 10.0, MidpointRounding.AwayFromZero) / 10.0);
    }
}

internal sealed record Edid
{
    internal static readonly byte[] Header = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

    public string? Manufacturer { get; set; }
    public string? Name { get; set; }
    public (uint W, uint H)? SizeMm { get; set; }
    public (uint W, uint H)? NativeResolution { get; set; }

    public static Edid? Parse(ReadOnlySpan<byte> b)
    {
        if (b.Length < 128 || !b[..8].SequenceEqual(Header))
            return null;

        var edid = new Edid();

        // Manufacturer ID: 3 letters with 5 bits each, big endian.
        var id = (b[8] << 8) | b[9];
        var letters = new string([
            (char)('@' + ((id >> 10) & 0x1F)),
            (char)('@' + ((id >> 5) & 0x1F)),
            (char)('@' + (id & 0x1F)),
        ]);
        if (letters.All(char.IsAsciiLetterUpper))
            edid.Manufacturer = letters;

        // Basic screen size in cm (bytes 21/22); refined by the detailed timing below.
        if (b[21] > 0 && b[22] > 0)
            edid.SizeMm = ((uint)b[21] * 10, (uint)b[22] * 10);

        // Four 18-byte descriptors at 54, 72, 90, 108.
        var firstTiming = true;
        for (var offset = 54; offset + 18 <= 126; offset += 18)
        {
            var d = b.Slice(offset, 18);
            var pixelClock = d[0] | (d[1] << 8);
            if (pixelClock != 0)
            {
                // Detailed timing descriptor; the first one is the preferred/native mode.
                if (!firstTiming)
                    continue;
                firstTiming = false;
                var hActive = (uint)(d[2] | ((d[4] & 0xF0) << 4));
                var vActive = (uint)(d[5] | ((d[7] & 0xF0) << 4));
                if (hActive > 0 && vActive > 0)
                    edid.NativeResolution = (hActive, vActive);
                var wMm = (uint)(d[12] | ((d[14] & 0xF0) << 4));
                var hMm = (uint)(d[13] | ((d[14] & 0x0F) << 8));
                if (wMm > 0 && hMm > 0)
                    edid.SizeMm = (wMm, hMm);
            }
            else if (d[3] == 0xFC)
            {
                // Display product name, terminated by 0x0A and padded with spaces.
                var chars = new List<char>();
                foreach (var c in d[5..18])
                {
                    if (c == 0x0A)
                        break;
                    chars.Add((char)c);
                }
                var text = new string(chars.ToArray()).Trim();
                if (text.Length > 0)
                    edid.Name = text;
            }
        }

        return edid;
    }
}
