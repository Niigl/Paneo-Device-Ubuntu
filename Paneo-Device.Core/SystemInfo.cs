// Collects basic system information for registration and status reports.
//
// On Linux everything is read from /proc and /etc/os-release (no extra packages needed).
// Other platforms (development on Windows) get best-effort values.

using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Paneo.Device.V1;

namespace Paneo.Device.Core;

public static class SystemInfo
{
    static readonly Lazy<Dictionary<string, string>> OsRelease = new(ReadOsRelease);

    public static string Hostname()
    {
        try
        {
            var name = System.Net.Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }
        catch
        {
            // fall through
        }
        return string.IsNullOrWhiteSpace(Environment.MachineName) ? "unknown" : Environment.MachineName;
    }

    /// <summary>Distribution name, e.g. "Ubuntu".</summary>
    public static string OsName()
    {
        if (OsRelease.Value.TryGetValue("NAME", out var name))
            return name;
        if (OperatingSystem.IsWindows())
            return "Windows";
        if (OperatingSystem.IsLinux())
            return "Linux";
        return RuntimeInformation.OSDescription;
    }

    /// <summary>Distribution version, e.g. "24.04".</summary>
    public static string OsVersion()
    {
        if (OsRelease.Value.TryGetValue("VERSION_ID", out var version))
            return version;
        return OperatingSystem.IsLinux() ? "" : Environment.OSVersion.Version.ToString();
    }

    /// <summary>Kernel release, e.g. "6.8.0-45-generic".</summary>
    public static string KernelVersion()
    {
        var release = ReadTrimmed("/proc/sys/kernel/osrelease");
        if (release is not null)
            return release;
        return OperatingSystem.IsLinux() ? "" : Environment.OSVersion.Version.ToString();
    }

    public static ulong UptimeSeconds()
    {
        var text = ReadTrimmed("/proc/uptime");
        if (text is not null)
        {
            var first = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) && secs >= 0)
                return (ulong)secs;
        }
        return (ulong)(Environment.TickCount64 / 1000);
    }

    /// <summary>(total, used) memory in bytes. Used = total - available, like `free`.</summary>
    public static (ulong Total, ulong Used) Memory()
    {
        var lines = ReadLines("/proc/meminfo");
        if (lines is not null)
        {
            ulong? total = null, available = null, free = null;
            foreach (var line in lines)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !ulong.TryParse(parts[1], out var kib))
                    continue;
                switch (parts[0])
                {
                    case "MemTotal:": total = kib * 1024; break;
                    case "MemAvailable:": available = kib * 1024; break;
                    case "MemFree:": free = kib * 1024; break;
                }
            }
            if (total is { } t)
            {
                var avail = Math.Min(available ?? free ?? 0, t);
                return (t, t - avail);
            }
        }

        if (WindowsNative.Memory() is { } win)
            return win;

        var gc = GC.GetGCMemoryInfo();
        var totalBytes = (ulong)Math.Max(0, gc.TotalAvailableMemoryBytes);
        return (totalBytes, 0);
    }

    static Dictionary<string, string> ReadOsRelease()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = ReadLines("/etc/os-release") ?? ReadLines("/usr/lib/os-release");
        if (lines is null)
            return result;
        foreach (var line in lines)
        {
            var idx = line.IndexOf('=');
            if (idx <= 0 || line.TrimStart().StartsWith('#'))
                continue;
            var value = line[(idx + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
                value = value[1..^1];
            result[line[..idx].Trim()] = value;
        }
        return result;
    }

    internal static string? ReadTrimmed(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    static string[]? ReadLines(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllLines(path) : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Keeps the previous CPU sample so the usage can be computed between two calls.</summary>
public sealed class StatusCollector
{
    readonly ILogger _log;
    (ulong Busy, ulong Total)? _lastCpu;
    bool _cpuWarned;

    public StatusCollector(ILogger log)
    {
        _log = log;
        _lastCpu = ReadCpuTimes();
    }

    public DeviceStatus Collect()
    {
        var (memTotal, memUsed) = SystemInfo.Memory();
        var status = new DeviceStatus
        {
            Hostname = SystemInfo.Hostname(),
            OsName = SystemInfo.OsName(),
            OsVersion = SystemInfo.OsVersion(),
            KernelVersion = SystemInfo.KernelVersion(),
            UptimeSeconds = SystemInfo.UptimeSeconds(),
            CpuUsagePercent = CpuUsage(),
            MemoryTotalBytes = memTotal,
            MemoryUsedBytes = memUsed,
            CollectedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        status.Displays.AddRange(Displays.Detect());
        return status;
    }

    /// <summary>Global CPU usage in percent since the previous call (0 if unknown).</summary>
    float CpuUsage()
    {
        var now = ReadCpuTimes();
        if (now is null)
        {
            if (!_cpuWarned && OperatingSystem.IsLinux())
                _log.LogWarning("cannot read CPU usage from /proc/stat");
            _cpuWarned = true;
            return 0;
        }

        var last = _lastCpu;
        _lastCpu = now;
        if (last is null)
            return 0;

        var total = now.Value.Total - last.Value.Total;
        var busy = now.Value.Busy - last.Value.Busy;
        if (now.Value.Total < last.Value.Total || now.Value.Busy < last.Value.Busy || total == 0)
            return 0;
        return (float)Math.Round(busy * 100.0 / total, 1);
    }

    /// <summary>Aggregated jiffies from the "cpu" line of /proc/stat.</summary>
    internal static (ulong Busy, ulong Total)? ReadCpuTimes()
    {
        if (OperatingSystem.IsWindows())
            return WindowsNative.CpuTimes();
        var text = SystemInfo.ReadTrimmed("/proc/stat");
        if (text is null)
            return null;
        var line = text.Split('\n').FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
        return line is null ? null : ParseCpuLine(line);
    }

    /// <summary>"cpu  user nice system idle iowait irq softirq steal guest guest_nice"</summary>
    internal static (ulong Busy, ulong Total)? ParseCpuLine(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(f => ulong.TryParse(f, out var v) ? v : 0UL).ToArray();
        if (fields.Length < 4)
            return null;
        // guest / guest_nice are already contained in user / nice.
        var counted = fields.Take(8).ToArray();
        ulong total = 0;
        foreach (var v in counted)
            total += v;
        var idle = counted[3] + (counted.Length > 4 ? counted[4] : 0);
        return (total - idle, total);
    }
}
