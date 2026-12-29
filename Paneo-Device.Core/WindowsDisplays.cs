// Display detection on Windows.
//
// QueryDisplayConfig lists the active display paths (one per monitor that is part of the
// desktop). For every target DisplayConfigGetDeviceInfo returns the connector type
// (HDMI, DisplayPort, ...), the monitor's friendly name, its preferred (native) mode and
// the device path, which points to the monitor's EDID in the registry
// (HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\<model>\<instance>\Device Parameters\EDID).
// The EDID is parsed with the same code as on Linux.
//
// Works from a console app or a service; in sessions without a physical display (RDP,
// some VMs) the list is simply empty or contains the virtual adapter.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Paneo.Device.V1;

namespace Paneo.Device.Core;


internal static class WindowsDisplays
{
    [SupportedOSPlatform("windows")]
    public static List<ConnectedDisplay> Detect()
    {
        var displays = new List<ConnectedDisplay>();
        try
        {
            foreach (var target in ActiveTargets())
            {
                var name = TargetName(target.AdapterId, target.Id);
                var preferred = PreferredMode(target.AdapterId, target.Id);
                var edid = name is { } n ? ReadEdid(n.DevicePath) : null;

                var technology = name?.OutputTechnology ?? target.OutputTechnology;
                var connector = $"{ConnectorPrefix(technology)}-{(name?.ConnectorInstance ?? 0) + 1}";

                var display = Displays.BuildDisplay(connector, edid, preferred, RotationDegrees(target.Rotation));
                if (display.Name.Length == 0 && name is { FriendlyName.Length: > 0 })
                    display.Name = name.Value.FriendlyName;
                if (display.Manufacturer.Length == 0 && name is { EdidManufacturerId: not 0 } m)
                    display.Manufacturer = DecodeManufacturer(m.EdidManufacturerId);
                displays.Add(display);
            }
        }
        catch (Exception e) when (e is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            // Not detectable (e.g. Windows Server Core without display stack).
        }

        // Same connector twice (e.g. two adapters both report "HDMI-1"): make it unique.
        foreach (var group in displays.GroupBy(d => d.Connector).Where(g => g.Count() > 1))
        {
            var i = 0;
            foreach (var d in group.Skip(1))
                d.Connector = $"{d.Connector}.{++i}";
        }

        displays.Sort((a, b) => string.CompareOrdinal(a.Connector, b.Connector));
        return displays;
    }

    /// <summary>Linux-like connector names: HDMI-1, DP-2, eDP-1, ...</summary>
    internal static string ConnectorPrefix(uint technology) => technology switch
    {
        0 => "VGA",
        1 => "SVIDEO",
        2 => "Composite",
        3 => "Component",
        4 => "DVI",
        5 => "HDMI",
        6 => "LVDS",
        8 => "D-JPN",
        9 => "SDI",
        10 => "DP",
        11 => "eDP",
        12 => "UDI",
        13 => "eUDI",
        14 => "SDTV",
        15 => "Miracast",
        16 => "Indirect",
        17 => "Virtual",
        18 => "DP-USB",
        0x80000000 => "Internal",
        _ => "Unknown",
    };

    /// <summary>EDID manufacturer ID as reported by DisplayConfig (bytes swapped) -> "DEL".</summary>
    internal static string DecodeManufacturer(ushort id)
    {
        var be = (ushort)((id >> 8) | (id << 8));
        var letters = new string([
            (char)('@' + ((be >> 10) & 0x1F)),
            (char)('@' + ((be >> 5) & 0x1F)),
            (char)('@' + (be & 0x1F)),
        ]);
        return letters.All(char.IsAsciiLetterUpper) ? letters : "";
    }

    // --- DisplayConfig -----------------------------------------------------

    readonly record struct Target(Luid AdapterId, uint Id, uint OutputTechnology, uint Rotation);

    /// <summary>DISPLAYCONFIG_ROTATION (1 = identity, 2 = 90, 3 = 180, 4 = 270) -> degrees, null if unknown.</summary>
    internal static uint? RotationDegrees(uint rotation) => rotation switch
    {
        1 => 0,
        2 => 90,
        3 => 180,
        4 => 270,
        _ => null,
    };

    readonly record struct TargetInfo(string FriendlyName, string DevicePath, uint OutputTechnology, uint ConnectorInstance, ushort EdidManufacturerId);

    static List<Target> ActiveTargets()
    {
        const int ErrorInsufficientBuffer = 122;

        while (true)
        {
            Check(Native.GetDisplayConfigBufferSizes(Native.QdcOnlyActivePaths, out var pathCount, out var modeCount));
            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            var rc = Native.QueryDisplayConfig(Native.QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (rc == ErrorInsufficientBuffer)
                continue; // topology changed in between
            Check(rc);

            var seen = new HashSet<(Luid, uint)>();
            var result = new List<Target>();
            foreach (var p in paths.AsSpan(0, (int)pathCount))
            {
                if (p.TargetInfo.TargetAvailable == 0)
                    continue;
                // Cloned desktops share a target; report each monitor once.
                if (seen.Add((p.TargetInfo.AdapterId, p.TargetInfo.Id)))
                    result.Add(new Target(p.TargetInfo.AdapterId, p.TargetInfo.Id, p.TargetInfo.OutputTechnology, p.TargetInfo.Rotation));
            }
            return result;
        }
    }

    static TargetInfo? TargetName(Luid adapter, uint id)
    {
        var info = new TargetDeviceName
        {
            Header = new DeviceInfoHeader
            {
                Type = Native.GetTargetName,
                Size = (uint)Unsafe.SizeOf<TargetDeviceName>(),
                AdapterId = adapter,
                Id = id,
            },
        };
        if (Native.DisplayConfigGetDeviceInfo(ref info) != 0)
            return null;
        return new TargetInfo(
            CString(info.FriendlyName),
            CString(info.DevicePath),
            info.OutputTechnology,
            info.ConnectorInstance,
            info.EdidManufactureId);
    }

    static (uint, uint)? PreferredMode(Luid adapter, uint id)
    {
        var info = new TargetPreferredMode
        {
            Header = new DeviceInfoHeader
            {
                Type = Native.GetTargetPreferredMode,
                Size = (uint)Unsafe.SizeOf<TargetPreferredMode>(),
                AdapterId = adapter,
                Id = id,
            },
        };
        if (Native.DisplayConfigGetDeviceInfo(ref info) != 0 || info.Width == 0 || info.Height == 0)
            return null;
        return (info.Width, info.Height);
    }

    /// <summary>
    /// "\\?\DISPLAY#DEL4123#5&amp;2b1a&amp;0&amp;UID4352#{e6f07b5f-...}" ->
    /// HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\DEL4123\5&amp;2b1a&amp;0&amp;UID4352\Device Parameters\EDID
    /// </summary>
    internal static string? EdidRegistryPath(string devicePath)
    {
        var parts = devicePath.Split('#');
        if (parts.Length < 3 || parts[1].Length == 0 || parts[2].Length == 0)
            return null;
        return $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters";
    }

    [SupportedOSPlatform("windows")]
    static Edid? ReadEdid(string devicePath)
    {
        var path = EdidRegistryPath(devicePath);
        if (path is null)
            return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key?.GetValue("EDID") is byte[] bytes ? Edid.Parse(bytes) : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    static string CString(ReadOnlySpan<ushort> utf16)
    {
        var chars = MemoryMarshal.Cast<ushort, char>(utf16);
        var end = chars.IndexOf((char)0);
        return (end < 0 ? chars : chars[..end]).ToString().Trim();
    }

    static void Check(int rc)
    {
        if (rc != 0)
            throw new Win32Exception(rc);
    }

    sealed class Win32Exception(int code) : Exception($"Win32 error {code}");

    // --- native layout (wingdi.h) -----------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Luid(uint LowPart, int HighPart);

    [StructLayout(LayoutKind.Sequential)]
    struct PathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshRateNumerator;
        public uint RefreshRateDenominator;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PathInfo
    {
        public PathSourceInfo SourceInfo;
        public PathTargetInfo TargetInfo;
        public uint Flags;
    }

    /// <summary>DISPLAYCONFIG_MODE_INFO: header + 48 byte union (only the size matters here).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct ModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public ulong U0, U1, U2, U3, U4, U5;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    // UTF-16 buffers as ushort: "char" fields would be marshaled as ANSI (non-blittable).
    [InlineArray(64)]
    struct Chars64
    {
        ushort _first;
    }

    [InlineArray(128)]
    struct Chars128
    {
        ushort _first;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TargetDeviceName
    {
        public DeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        public Chars64 FriendlyName;
        public Chars128 DevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TargetPreferredMode
    {
        public DeviceInfoHeader Header;
        public uint Width;
        public uint Height;
        // DISPLAYCONFIG_TARGET_MODE (DISPLAYCONFIG_VIDEO_SIGNAL_INFO), 8-byte aligned
        public ulong PixelRate;
        public uint HSyncNumerator, HSyncDenominator, VSyncNumerator, VSyncDenominator;
        public uint ActiveWidth, ActiveHeight, TotalWidth, TotalHeight;
        public uint VideoStandard;
        public uint ScanLineOrdering;
    }

    static class Native
    {
        public const uint QdcOnlyActivePaths = 0x2;
        public const uint GetTargetName = 2;
        public const uint GetTargetPreferredMode = 3;

        [DllImport("user32.dll")]
        public static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        public static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray,
            ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        public static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName request);

        [DllImport("user32.dll")]
        public static extern int DisplayConfigGetDeviceInfo(ref TargetPreferredMode request);
    }
}
