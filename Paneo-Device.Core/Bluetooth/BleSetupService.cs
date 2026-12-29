// Bluetooth setup by the app: advertises while the setup window is open, authenticates the app
// with the code shown on the device and runs its commands.

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Paneo.Device.Core.Bluetooth;

[SupportedOSPlatform("linux")]
public sealed class BleSetupService(ConfigHolder config, AgentStatus status, ILogger log)
{
    static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);
    static readonly JsonSerializerOptions Options = JsonSerializerOptions.Web;

    readonly SetupWindow _window = new(DateTimeOffset.UtcNow);
    readonly SemaphoreSlim _send = new(1, 1);
    readonly SemaphoreSlim _commands = new(1, 1);
    readonly Lock _state = new();

    BlueZServer? _server;
    byte[]? _secret;
    BleSession? _session;
    BleTerminal? _terminal;
    string _device = "";
    int _packetSize = 20;
    CancellationToken _stopping;

    sealed record Packet(string Device, byte[] Data, int Mtu);

    public async Task RunAsync(CancellationToken ct)
    {
        _stopping = ct;
        var warned = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ServeAsync(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.Log(warned ? LogLevel.Debug : LogLevel.Warning,
                    "bluetooth not available: {Error}; retrying every {Seconds}s", Errors.Describe(e), (int)Retry.TotalSeconds);
                warned = true;
            }
            finally
            {
                EndSession();
                _secret = null;
                status.Setup = null;
                _server?.Dispose();
                _server = null;
            }
            try
            {
                await Task.Delay(Retry, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Name in the advertisement, the last characters tell several devices apart.</summary>
    string DeviceName()
    {
        var key = Store.Open(config.Current.StateDir).ReadKey();
        if (key is null)
            return "Paneo";
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(key);
        return "Paneo-" + Identity.FingerprintOf(ecdsa)[..4];
    }

    async Task ServeAsync(CancellationToken ct)
    {
        // Creates the key if needed, also without any configuration.
        Identity.LoadOrCreate(Store.Open(config.Current.StateDir), config.Current.DeviceName, log);
        var name = DeviceName();
        await NetworkManager.TryRunAsync("rfkill", ["unblock", "bluetooth"], ct);
        var packets = Channel.CreateBounded<Packet>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.DropWrite });
        _server = await BlueZServer.StartAsync(name,
            (device, data, mtu) => packets.Writer.TryWrite(new Packet(device, data, mtu)),
            EndSession);
        var owner = await _server.OwnerAsync() ?? throw new IOException("BlueZ is not running");
        log.LogInformation("bluetooth ready as {Name}", name);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receive = ReceiveAsync(packets.Reader, stop.Token);
        try
        {
            while (true)
            {
                await _server.CheckAsync(owner);
                await UpdateWindowAsync(name);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                if (receive.IsFaulted)
                    await receive;
            }
        }
        finally
        {
            await stop.CancelAsync();
            try { await receive; }
            catch (Exception) { }
        }
    }

    async Task UpdateWindowAsync(string name)
    {
        var now = DateTimeOffset.UtcNow;
        bool open;
        lock (_state)
        {
            if (_terminal is { } terminal)
            {
                if (now - terminal.LastInput > BleTerminal.IdleLimit)
                {
                    terminal.Dispose();
                    _terminal = null;
                }
                else
                    _window.Activity(now);
            }
            open = _window.IsOpen(now, config.Current.IsComplete, status.Pending is not null, status.Connected);
        }

        if (open && _secret is null)
        {
            _secret = RandomNumberGenerator.GetBytes(BleProtocol.SecretLength);
            var code = BleProtocol.Base32(_secret);
            status.Setup = new SetupInfo(name, code);
            log.LogInformation("bluetooth setup open: device {Name}, code {Code}", name, code);
        }
        else if (!open && _secret is not null)
        {
            EndSession();
            _secret = null;
            status.Setup = null;
            log.LogInformation("bluetooth setup closed");
        }
        await _server!.AdvertiseAsync(open);
    }

    void EndSession()
    {
        lock (_state)
        {
            _terminal?.Dispose();
            _terminal = null;
            _session?.Dispose();
            _session = null;
        }
    }

    async Task ReceiveAsync(ChannelReader<Packet> packets, CancellationToken ct)
    {
        var assembler = new BleAssembler();
        var from = "";
        await foreach (var packet in packets.ReadAllAsync(ct))
        {
            if (packet.Device != from)
            {
                assembler = new BleAssembler();
                from = packet.Device;
            }
            if (assembler.Add(packet.Data) is not { Length: > 0 } message)
                continue;
            // A notification carries 3 bytes less than the MTU.
            var packetSize = Math.Clamp(packet.Mtu - 3, 20, 512);

            if (message[0] == BleProtocol.Hello)
                await HelloAsync(packet.Device, message, packetSize, ct);
            else if (packet.Device == _device)
                await HandleAsync(message, ct);
        }
    }

    async Task HelloAsync(string device, byte[] message, int packetSize, CancellationToken ct)
    {
        _device = device;
        _packetSize = packetSize;
        EndSession();
        if (_secret is not { } secret || message.Length != 1 + BleProtocol.NonceLength)
        {
            await SendErrorAsync("closed", ct);
            return;
        }
        var nonce = RandomNumberGenerator.GetBytes(BleProtocol.NonceLength);
        lock (_state)
            _session = new BleSession(secret, message[1..], nonce);
        await SendPlainAsync([BleProtocol.Hello, .. nonce], ct);
    }

    async Task HandleAsync(byte[] message, CancellationToken ct)
    {
        byte[]? plain;
        lock (_state)
        {
            plain = _session?.Open(message);
            if (plain is not null)
                _window.Activity(DateTimeOffset.UtcNow);
        }
        if (plain is null)
        {
            log.LogWarning("bluetooth: rejected a message (wrong setup code or no session)");
            EndSession();
            await SendErrorAsync("auth", ct);
            return;
        }

        if (message[0] == BleProtocol.Terminal)
            _terminal?.Write(plain);
        else if (message[0] == BleProtocol.Json)
            // Commands run one after the other, without holding up the terminal.
            _ = CommandAsync(plain, _session, ct);
    }

    async Task CommandAsync(byte[] json, BleSession? session, CancellationToken ct)
    {
        await _commands.WaitAsync(ct);
        try
        {
            // The app may have disconnected while the command was waiting.
            if (session is null || session != _session)
                return;
            object response;
            var id = 0;
            var command = "";
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                id = root.GetProperty("id").GetInt32();
                command = root.GetProperty("cmd").GetString() ?? "";
                var args = root.TryGetProperty("args", out var a) ? a : default;
                log.LogInformation("bluetooth command {Command}", command);
                response = new { id, ok = true, result = await RunCommandAsync(command, args, ct) };
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("bluetooth command {Command} failed: {Error}", command, Errors.Describe(e));
                response = new { id, ok = false, error = e.Message };
            }
            await SendAsync(session, BleProtocol.Json, JsonSerializer.SerializeToUtf8Bytes(response, Options), ct);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _commands.Release();
        }
    }

    static T Args<T>(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object
            ? args.Deserialize<T>(Options)!
            : throw new ArgumentException("args fehlt");

    async Task<object?> RunCommandAsync(string command, JsonElement args, CancellationToken ct)
    {
        switch (command)
        {
            case "status":
                return Status();
            case "wifi.scan":
                return new { networks = await NetworkManager.ScanAsync(ct) };
            case "wifi.set":
                await NetworkManager.ApplyWifiAsync(Args<WifiRequest>(args), ct);
                return new { interfaces = NetworkManager.Interfaces() };
            case "lan.set":
                await NetworkManager.ApplyLanAsync(Args<LanRequest>(args), ct);
                return new { interfaces = NetworkManager.Interfaces() };
            case "config.set":
                config.Apply(Args<ProvisionRequest>(args));
                return Status();
            case "term.open":
                OpenTerminal(Args<TerminalSize>(args));
                return null;
            case "term.resize":
                var size = Args<TerminalSize>(args);
                _terminal?.Resize(size.Cols, size.Rows);
                return null;
            case "term.close":
                lock (_state)
                {
                    _terminal?.Dispose();
                    _terminal = null;
                }
                return null;
            default:
                throw new InvalidOperationException($"Unbekannter Befehl '{command}', Agent aktualisieren");
        }
    }

    sealed record TerminalSize(int Cols, int Rows);

    void OpenTerminal(TerminalSize size)
    {
        if (!Environment.IsPrivilegedProcess)
            throw new InvalidOperationException("Der Agent läuft nicht als root");
        lock (_state)
        {
            var session = _session ?? throw new InvalidOperationException("Keine Verbindung");
            _terminal?.Dispose();
            _terminal = new BleTerminal(size.Cols, size.Rows,
                data => SendAsync(session, BleProtocol.Terminal, data, _stopping),
                async code =>
                {
                    lock (_state)
                        _terminal = null;
                    await SendAsync(session, BleProtocol.Json,
                        JsonSerializer.SerializeToUtf8Bytes(new { @event = "term.exit", code }, Options), _stopping);
                });
        }
    }

    object Status()
    {
        var cfg = config.Current;
        var key = Store.Open(cfg.StateDir).ReadKey();
        string? fingerprint = null;
        if (key is not null)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(key);
            fingerprint = Identity.FingerprintOf(ecdsa)[..Identity.FingerprintLength];
        }
        return new
        {
            version = DeviceAgent.Version,
            deviceName = cfg.DeviceName,
            fingerprint,
            configured = cfg.IsComplete,
            pending = status.Pending is not null,
            connected = status.Connected,
            workerUrl = cfg.WorkerUrl,
            grpcEndpoint = cfg.GrpcEndpoint,
            interfaces = NetworkManager.Interfaces(),
        };
    }

    Task SendErrorAsync(string reason, CancellationToken ct) =>
        SendPlainAsync([BleProtocol.Error, .. System.Text.Encoding.UTF8.GetBytes(reason)], ct);

    async Task SendPlainAsync(byte[] message, CancellationToken ct)
    {
        await _send.WaitAsync(ct);
        try
        {
            await WritePacketsAsync(message, ct);
        }
        finally
        {
            _send.Release();
        }
    }

    /// <summary>Encrypting and sending stay together, the message counter has to match the order.</summary>
    async Task SendAsync(BleSession session, byte type, byte[] data, CancellationToken ct)
    {
        await _send.WaitAsync(ct);
        try
        {
            byte[] message;
            lock (_state)
            {
                if (session != _session)
                    return;
                message = session.Seal(type, data);
            }
            await WritePacketsAsync(message, ct);
        }
        finally
        {
            _send.Release();
        }
    }

    async Task WritePacketsAsync(byte[] message, CancellationToken ct)
    {
        foreach (var packet in BleProtocol.Split(message, _packetSize))
        {
            _server?.Notify(packet);
            // BlueZ drops notifications which arrive faster than the radio sends them.
            await Task.Delay(10, ct);
        }
    }
}
