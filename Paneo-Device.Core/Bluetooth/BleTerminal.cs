// Terminal of the app: the normal login of the system on a pseudo terminal. It asks for the
// root password of the device, the agent neither knows nor stores it.

using System.Runtime.Versioning;

namespace Paneo.Device.Core.Bluetooth;

[SupportedOSPlatform("linux")]
internal sealed class BleTerminal : IDisposable
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);

    readonly LinuxPty _pty;
    readonly CancellationTokenSource _stop = new();

    public DateTimeOffset LastInput { get; private set; } = DateTimeOffset.UtcNow;

    public BleTerminal(int cols, int rows, Func<byte[], Task> output, Func<int, Task> exited)
    {
        var environment = new Dictionary<string, string>
        {
            ["TERM"] = "xterm-256color",
            ["LANG"] = Environment.GetEnvironmentVariable("LANG") ?? "C.UTF-8",
            ["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
        };
        var login = File.Exists("/bin/login") ? "/bin/login" : "/usr/bin/login";
        _pty = LinuxPty.Start(login, ["root"], environment, "/", cols, rows);
        _ = Task.Factory.StartNew(() => Pump(output, exited), TaskCreationOptions.LongRunning);
    }

    void Pump(Func<byte[], Task> output, Func<int, Task> exited)
    {
        var buffer = new byte[1024];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var n = _pty.Read(buffer, 200);
                if (n == 0)
                    break;
                if (n > 0)
                    output(buffer[..n]).GetAwaiter().GetResult();
                else if (_pty.HasExited)
                    break;
            }
            if (!_stop.IsCancellationRequested)
            {
                _pty.Terminate();
                exited(_pty.WaitForExit()).GetAwaiter().GetResult();
            }
        }
        catch (Exception)
        {
            // The app is gone.
        }
        finally
        {
            _pty.Dispose();
        }
    }

    public void Write(byte[] data)
    {
        LastInput = DateTimeOffset.UtcNow;
        if (!_stop.IsCancellationRequested)
            _pty.Write(data);
    }

    public void Resize(int cols, int rows) => _pty.Resize(cols, rows);

    /// <summary>The reading thread ends the shell and closes the terminal.</summary>
    public void Dispose() => _stop.Cancel();
}
