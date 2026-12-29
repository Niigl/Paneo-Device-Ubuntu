// A login shell on a pseudo terminal (Linux, glibc). The process is started with posix_spawn:
// forking a .NET process by hand is not safe.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Paneo.Device.Core;

[SupportedOSPlatform("linux")]
internal sealed class LinuxPty : IDisposable
{
    const int O_RDWR = 2;
    const int O_NOCTTY = 0x100;
    const int O_CLOEXEC = 0x80000;
    const short POSIX_SPAWN_SETSID = 0x80;
    const nuint TIOCSWINSZ = 0x5414;
    const int SIGHUP = 1;
    const int SIGKILL = 9;
    const int WNOHANG = 1;
    const int EINTR = 4;

    [StructLayout(LayoutKind.Sequential)]
    struct WinSize
    {
        public ushort Rows, Cols, XPixel, YPixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int Fd;
        public short Events, Revents;
    }

    const short POLLIN = 1;

    [DllImport("libc", SetLastError = true)] static extern int posix_openpt(int flags);
    [DllImport("libc", SetLastError = true)] static extern int grantpt(SafeFileHandle fd);
    [DllImport("libc", SetLastError = true)] static extern int unlockpt(SafeFileHandle fd);
    [DllImport("libc")] static extern int ptsname_r(SafeFileHandle fd, byte[] buffer, nuint length);
    [DllImport("libc", SetLastError = true)] static extern int ioctl(SafeFileHandle fd, nuint request, ref WinSize size);
    [DllImport("libc", SetLastError = true)] static extern nint read(SafeFileHandle fd, byte[] buffer, nuint count);
    [DllImport("libc", SetLastError = true)] static extern nint write(SafeFileHandle fd, ref byte buffer, nuint count);
    [DllImport("libc", SetLastError = true)] static extern int poll(ref PollFd fds, nuint count, int timeoutMs);
    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int signal);
    [DllImport("libc", SetLastError = true)] static extern int waitpid(int pid, out int status, int options);

    [DllImport("libc")] static extern int posix_spawn_file_actions_init(IntPtr actions);
    [DllImport("libc")] static extern int posix_spawn_file_actions_destroy(IntPtr actions);
    [DllImport("libc")] static extern int posix_spawn_file_actions_addopen(IntPtr actions, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);
    [DllImport("libc")] static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int fd, int newFd);
    [DllImport("libc")] static extern int posix_spawn_file_actions_addchdir_np(IntPtr actions, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport("libc")] static extern int posix_spawnattr_init(IntPtr attr);
    [DllImport("libc")] static extern int posix_spawnattr_destroy(IntPtr attr);
    [DllImport("libc")] static extern int posix_spawnattr_setflags(IntPtr attr, short flags);
    [DllImport("libc")] static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr actions, IntPtr attr, IntPtr[] argv, IntPtr[] envp);

    readonly SafeFileHandle _master;
    readonly int _pid;
    readonly Lock _exit = new();
    int? _exitCode;

    LinuxPty(SafeFileHandle master, int pid)
    {
        _master = master;
        _pid = pid;
    }

    public static LinuxPty Start(string shell, string[] args, IReadOnlyDictionary<string, string> environment,
        string workingDirectory, int cols, int rows)
    {
        var fd = posix_openpt(O_RDWR | O_NOCTTY | O_CLOEXEC);
        if (fd < 0)
            throw Failed("posix_openpt", Marshal.GetLastPInvokeError());
        var master = new SafeFileHandle(fd, ownsHandle: true);
        var strings = new List<IntPtr>();
        // Opaque glibc structs (80 and 336 bytes on 64 bit), generously sized.
        var actions = Marshal.AllocHGlobal(1024);
        var attr = Marshal.AllocHGlobal(1024);
        try
        {
            if (grantpt(master) != 0 || unlockpt(master) != 0)
                throw Failed("unlockpt", Marshal.GetLastPInvokeError());
            var buffer = new byte[128];
            var error = ptsname_r(master, buffer, (nuint)buffer.Length);
            if (error != 0)
                throw Failed("ptsname_r", error);
            var slave = System.Text.Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));

            Check("posix_spawn_file_actions_init", posix_spawn_file_actions_init(actions));
            Check("posix_spawnattr_init", posix_spawnattr_init(attr));
            // New session first, then opening the terminal makes it the controlling terminal.
            Check("posix_spawnattr_setflags", posix_spawnattr_setflags(attr, POSIX_SPAWN_SETSID));
            Check("addopen", posix_spawn_file_actions_addopen(actions, 0, slave, O_RDWR, 0));
            Check("adddup2", posix_spawn_file_actions_adddup2(actions, 0, 1));
            Check("adddup2", posix_spawn_file_actions_adddup2(actions, 0, 2));
            Check("addchdir", posix_spawn_file_actions_addchdir_np(actions, workingDirectory));

            IntPtr[] Native(IEnumerable<string> values)
            {
                var pointers = values.Select(Marshal.StringToCoTaskMemUTF8).ToList();
                strings.AddRange(pointers);
                pointers.Add(IntPtr.Zero);
                return [.. pointers];
            }

            var size = new WinSize { Cols = Clamp(cols), Rows = Clamp(rows) };
            _ = ioctl(master, TIOCSWINSZ, ref size);

            Check($"posix_spawn {shell}", posix_spawn(out var pid, shell, actions, attr,
                Native([shell, .. args]), Native(environment.Select(e => $"{e.Key}={e.Value}"))));
            var pty = new LinuxPty(master, pid);
            master = null!;
            return pty;
        }
        finally
        {
            _ = posix_spawn_file_actions_destroy(actions);
            _ = posix_spawnattr_destroy(attr);
            Marshal.FreeHGlobal(actions);
            Marshal.FreeHGlobal(attr);
            strings.ForEach(Marshal.FreeCoTaskMem);
            master?.Dispose();
        }
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for output. Returns the number of bytes, -1 if there
    /// was none in time, 0 once the shell and all its children closed the terminal.
    /// </summary>
    public int Read(byte[] buffer, int timeoutMs)
    {
        var fds = new PollFd { Fd = (int)_master.DangerousGetHandle(), Events = POLLIN };
        var ready = poll(ref fds, 1, timeoutMs);
        if (ready == 0 || (ready < 0 && Marshal.GetLastPInvokeError() == EINTR))
            return -1;
        var n = read(_master, buffer, (nuint)buffer.Length);
        // An error is EIO: nobody has the terminal open any more.
        return n > 0 ? (int)n : 0;
    }

    public void Write(byte[] data)
    {
        var written = 0;
        while (written < data.Length)
        {
            var n = write(_master, ref data[written], (nuint)(data.Length - written));
            if (n > 0)
                written += (int)n;
            else if (Marshal.GetLastPInvokeError() != EINTR)
                return;
        }
    }

    public bool HasExited => TryReap() is not null;

    public void Resize(int cols, int rows)
    {
        var size = new WinSize { Cols = Clamp(cols), Rows = Clamp(rows) };
        _ = ioctl(_master, TIOCSWINSZ, ref size);
    }

    /// <summary>Ends the shell if it still runs: SIGHUP like a closed terminal window, then SIGKILL.</summary>
    public void Terminate()
    {
        if (TryReap() is not null)
            return;
        _ = kill(-_pid, SIGHUP);
        for (var i = 0; i < 20 && TryReap() is null; i++)
            Thread.Sleep(50);
        if (TryReap() is null)
        {
            _ = kill(-_pid, SIGKILL);
            _ = WaitForExit();
        }
    }

    public int WaitForExit()
    {
        int? code;
        while ((code = TryReap()) is null)
            Thread.Sleep(50);
        return code.Value;
    }

    int? TryReap()
    {
        lock (_exit)
        {
            if (_exitCode is null)
            {
                var result = waitpid(_pid, out var status, WNOHANG);
                if (result == _pid)
                    _exitCode = (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);
                else if (result < 0 && Marshal.GetLastPInvokeError() != EINTR)
                    _exitCode = -1;
            }
            return _exitCode;
        }
    }

    public void Dispose()
    {
        Terminate();
        _master.Dispose();
    }

    static ushort Clamp(int value) => (ushort)Math.Clamp(value, 1, 1000);

    static void Check(string call, int error)
    {
        if (error != 0)
            throw Failed(call, error);
    }

    static IOException Failed(string call, int error) => new($"{call} failed: {Marshal.GetPInvokeErrorMessage(error)}");
}
