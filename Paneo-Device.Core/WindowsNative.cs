// Windows fallbacks for CPU and memory (the agent can run on a Windows PC for testing).

using System.Runtime.InteropServices;

namespace Paneo.Device.Core;

internal static class WindowsNative
{
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    /// <summary>(total, used) physical memory in bytes.</summary>
    public static (ulong Total, ulong Used)? Memory()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (status.TotalPhys, status.TotalPhys - status.AvailPhys) : null;
    }

    /// <summary>(busy, total) CPU time in 100 ns ticks, summed over all cores.</summary>
    public static (ulong Busy, ulong Total)? CpuTimes()
    {
        if (!OperatingSystem.IsWindows() || !GetSystemTimes(out var idle, out var kernel, out var user))
            return null;
        // Kernel time includes idle time.
        var total = (ulong)(kernel + user);
        return (total - (ulong)idle, total);
    }
}
