// Terminal, updates and services of a Linux device, opened from the management frontend
// (master -> worker -> device). See Protos/session.proto.

using System.Runtime.Versioning;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Paneo.Device.V1;
using Paneo.Session.V1;

namespace Paneo.Device.Core;

[SupportedOSPlatform("linux")]
internal sealed class ManagementSessions(DeviceService.DeviceServiceClient client, string deviceId, ILogger log)
{
    const int MaxSessions = 8;
    int _active;

    /// <summary>Waits for session requests of the worker until cancelled.</summary>
    public async Task RunAsync(TimeSpan retry, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var call = client.ListenSessions(new ListenSessionsRequest { DeviceId = deviceId }, cancellationToken: ct);
                await foreach (var request in call.ResponseStream.ReadAllAsync(ct))
                    _ = RunSessionAsync(request, ct);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Unimplemented)
            {
                log.LogWarning("the worker does not support remote management yet, update the worker");
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogDebug("management channel lost: {Error}", Errors.Describe(e));
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                await Task.Delay(retry, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    async Task RunSessionAsync(SessionRequest request, CancellationToken connection)
    {
        var count = Interlocked.Increment(ref _active);
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(connection);
            using var call = client.Session(cancellationToken: connection);
            var channel = new SessionChannel(call.RequestStream, stop.Token);
            await call.RequestStream.WriteAsync(new SessionFrame { SessionId = request.SessionId }, connection);

            var input = new SessionInput();
            var reading = input.ReadAsync(call.ResponseStream, stop);
            log.LogInformation("management session started: {Kind}", request.Kind);
            try
            {
                if (count > MaxSessions)
                    throw new InvalidOperationException("Zu viele offene Sitzungen auf diesem Gerät");
                await DispatchAsync(request, channel, input, stop.Token);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.LogWarning("management session {Kind} failed: {Error}", request.Kind, Errors.Describe(e));
                await channel.SendAsync(new { type = "error", message = e.Message });
            }

            if (!stop.IsCancellationRequested)
            {
                await call.RequestStream.CompleteAsync();
                // Wait for the other side to finish, disposing the call would drop queued frames.
                await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(10), connection));
            }
            await stop.CancelAsync();
            log.LogInformation("management session ended: {Kind}", request.Kind);
        }
        catch (Exception e)
        {
            log.LogDebug("management session {Kind} aborted: {Error}", request.Kind, Errors.Describe(e));
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    static Task DispatchAsync(SessionRequest request, SessionChannel channel, SessionInput input, CancellationToken ct) =>
        request.Kind switch
        {
            "terminal" => TerminalAsync(request, channel, input, ct),
            "updates" => SystemCommands.CheckUpdatesAsync(channel, ct),
            "upgrade" => SystemCommands.UpgradeAsync(channel, ct),
            "services" => SystemCommands.ServicesAsync(channel, ct),
            "service-action" => SystemCommands.ServiceActionAsync(channel, request.Service, request.Action, ct),
            _ => throw new InvalidOperationException($"Unbekannte Aktion '{request.Kind}', Agent aktualisieren"),
        };

    static async Task TerminalAsync(SessionRequest request, SessionChannel channel, SessionInput input, CancellationToken ct)
    {
        var shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
            home = Environment.IsPrivilegedProcess ? "/root" : "/";

        // Not the environment of the agent: a fresh one, the login shell fills in the rest.
        var environment = new Dictionary<string, string>
        {
            ["TERM"] = "xterm-256color",
            ["HOME"] = home,
            ["USER"] = Environment.UserName,
            ["LOGNAME"] = Environment.UserName,
            ["SHELL"] = shell,
            ["LANG"] = Environment.GetEnvironmentVariable("LANG") ?? "C.UTF-8",
            ["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
        };

        using var pty = LinuxPty.Start(shell, ["-l"], environment, Directory.Exists(home) ? home : "/",
            (int)request.Cols, (int)request.Rows);
        input.Attach(pty);

        await Task.Factory.StartNew(() =>
        {
            var buffer = new byte[16 * 1024];
            while (!ct.IsCancellationRequested)
            {
                var n = pty.Read(buffer, 200);
                if (n == 0)
                    break;
                if (n > 0)
                    channel.SendAsync(buffer.AsMemory(0, n)).GetAwaiter().GetResult();
                // A background process may keep the terminal open after the shell is gone.
                else if (pty.HasExited)
                    break;
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        input.Attach(null);
        ct.ThrowIfCancellationRequested();
        pty.Terminate();
        await channel.SendAsync(new { type = "exit", code = pty.WaitForExit() });
    }

    /// <summary>Keyboard input and window size from the browser.</summary>
    sealed class SessionInput
    {
        readonly Lock _lock = new();
        readonly List<byte[]> _early = [];
        LinuxPty? _pty;
        (int Cols, int Rows)? _size;

        public void Attach(LinuxPty? pty)
        {
            lock (_lock)
            {
                _pty = pty;
                if (pty is null)
                    return;
                if (_size is { } size)
                    pty.Resize(size.Cols, size.Rows);
                _early.ForEach(pty.Write);
                _early.Clear();
            }
        }

        /// <summary>Ends <paramref name="stop"/> once the other side closed the session.</summary>
        public async Task ReadAsync(IAsyncStreamReader<SessionFrame> frames, CancellationTokenSource stop)
        {
            try
            {
                await foreach (var frame in frames.ReadAllAsync(stop.Token))
                {
                    lock (_lock)
                    {
                        if (!frame.Data.IsEmpty)
                        {
                            if (_pty is not null)
                                _pty.Write(frame.Data.ToByteArray());
                            else if (_early.Count < 64)
                                _early.Add(frame.Data.ToByteArray());
                        }
                        if (frame.Control.Length > 0 && Resize(frame.Control) is { } size)
                        {
                            _size = size;
                            _pty?.Resize(size.Cols, size.Rows);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Connection lost or session finished.
            }
            finally
            {
                try { await stop.CancelAsync(); }
                catch (ObjectDisposedException) { }
            }
        }

        static (int Cols, int Rows)? Resize(string control)
        {
            try
            {
                using var json = JsonDocument.Parse(control);
                var root = json.RootElement;
                return root.GetProperty("type").GetString() == "resize"
                    ? (root.GetProperty("cols").GetInt32(), root.GetProperty("rows").GetInt32())
                    : null;
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }
    }
}

/// <summary>Output of a session. Safe to use from several threads.</summary>
internal sealed class SessionChannel(IAsyncStreamWriter<SessionFrame> stream, CancellationToken ct)
{
    readonly SemaphoreSlim _gate = new(1, 1);

    public Task SendAsync(ReadOnlyMemory<byte> data) => WriteAsync(new SessionFrame { Data = ByteString.CopyFrom(data.Span) });

    public Task SendAsync(object control) =>
        WriteAsync(new SessionFrame { Control = JsonSerializer.Serialize(control, JsonSerializerOptions.Web) });

    async Task WriteAsync(SessionFrame frame)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(frame, ct);
        }
        finally
        {
            _gate.Release();
        }
    }
}
