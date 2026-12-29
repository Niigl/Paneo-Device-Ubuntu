// mTLS gRPC connection to the worker after approval: Hello, periodic status and
// automatic certificate renewal.

using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Paneo.Device.V1;

namespace Paneo.Device.Core;

/// <summary>Why the connection loop ended (it never ends on network errors, those are retried).</summary>
public enum ConnectionEnd
{
    /// <summary>The certificate expired before it could be renewed: the device must register again.</summary>
    CertificateExpired,
}

public sealed class DeviceConnection
{
    /// <summary>After a failed renewal attempt, wait this long before trying again.</summary>
    static readonly TimeSpan RenewRetry = TimeSpan.FromHours(1);
    static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(2);
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    readonly Config _cfg;
    readonly Store _store;
    readonly ContentStore _content;
    readonly string _keyPem;
    readonly string _csrPem;
    readonly ILogger _log;
    readonly AgentStatus? _status;
    Credentials _creds;
    DateTime? _lastRenewAttempt;
    TimeSpan _backoff = InitialBackoff;

    public DeviceConnection(Config cfg, Store store, ContentStore content, string keyPem, string csrPem, Credentials creds, ILogger log, AgentStatus? status = null)
    {
        _status = status;
        _cfg = cfg;
        _store = store;
        _content = content;
        _keyPem = keyPem;
        _csrPem = csrPem;
        _creds = creds;
        _log = log;
    }

    /// <summary>
    /// Keeps the connection alive, reconnecting with backoff on errors. Only returns when the
    /// certificate expired.
    /// </summary>
    public async Task<ConnectionEnd> RunAsync(CancellationToken ct)
    {
        var collector = new StatusCollector(_log);
        while (true)
        {
            var validity = Validity.OfPem(_creds.CertPem);
            if (validity.ExpiredAt(DateTimeOffset.UtcNow))
                return ConnectionEnd.CertificateExpired;

            try
            {
                _creds = await SessionAsync(collector, validity, ct);
                _backoff = InitialBackoff;
                _log.LogInformation("reconnecting with the renewed certificate");
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("gRPC connection lost: {Error}; reconnecting in {Seconds}s", Errors.Describe(e), (int)_backoff.TotalSeconds);
                await Task.Delay(_backoff, ct);
                _backoff = TimeSpan.FromSeconds(Math.Min(_backoff.TotalSeconds * 2, MaxBackoff.TotalSeconds));
            }
        }
    }

    GrpcChannel CreateChannel()
    {
        Uri endpoint;
        try
        {
            endpoint = new Uri(_cfg.GrpcEndpoint);
        }
        catch (UriFormatException e)
        {
            throw new InvalidOperationException($"invalid gRPC endpoint: {e.Message}", e);
        }

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(20),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            EnableMultipleHttp2Connections = true,
        };

        var ca = Tls.CertificateFromPem(_creds.CaPem);
        handler.SslOptions.ClientCertificates = [Tls.ClientCertificate(_creds.CertPem, _keyPem)];
        handler.SslOptions.RemoteCertificateValidationCallback = Tls.OnlyCa(ca, _cfg.GrpcDomain ?? endpoint.IdnHost);
        if (_cfg.GrpcDomain is { } domain)
            handler.SslOptions.TargetHost = domain;

        return GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
        });
    }

    static DateTime Deadline() => DateTime.UtcNow + CallTimeout;

    /// <summary>One connection. Returns the new credentials after a renewal (reconnect with them).</summary>
    async Task<Credentials> SessionAsync(StatusCollector collector, Validity validity, CancellationToken ct)
    {
        _log.LogInformation("connecting to worker via mTLS at {Endpoint}", _cfg.GrpcEndpoint);
        using var channel = CreateChannel();
        var client = new DeviceService.DeviceServiceClient(channel);

        var status = collector.Collect();
        List<ConnectedDisplay>? lastDisplays = null;
        LogDisplayChanges(ref lastDisplays, status.Displays);

        HelloResponse hello;
        try
        {
            hello = await client.HelloAsync(new HelloRequest
            {
                DeviceId = _creds.DeviceId,
                DeviceName = _cfg.DeviceName,
                AgentVersion = DeviceAgent.Version,
                Status = status,
            }, deadline: Deadline(), cancellationToken: ct);
        }
        catch (RpcException e)
        {
            if (ContentSync.IsDeviceRefused(e))
                _content.Clear();
            throw new IOException($"hello failed: {Errors.Describe(e)}", e);
        }

        if (!hello.Accepted)
            throw new InvalidOperationException($"worker refused hello: {hello.Message}");

        var interval = hello.StatusIntervalSeconds == 0
            ? _cfg.StatusInterval
            : TimeSpan.FromSeconds(hello.StatusIntervalSeconds);
        _log.LogInformation(
            "connected as device {DeviceId}, reporting status every {Seconds}s (certificate valid until {ValidUntil}, renewal from {RenewalFrom})",
            _creds.DeviceId, (int)interval.TotalSeconds, Validity.Format(validity.NotAfter), Validity.Format(validity.RenewalDueAt));
        _backoff = InitialBackoff;
        if (_status is not null)
            _status.Connected = true;

        // Schedules and files are synced next to the status reports, so a long download
        // does not delay them. Stops before the channel is closed.
        using var stopSync = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sync = new ContentSync(client, _creds.DeviceId, _content, _log).RunAsync(interval, stopSync.Token);
        // Terminal, updates and services exist on Linux only.
        var management = OperatingSystem.IsLinux()
            ? new ManagementSessions(client, _creds.DeviceId, _log).RunAsync(InitialBackoff * 5, stopSync.Token)
            : Task.CompletedTask;
        try
        {
            return await ReportAsync(client, collector, validity, interval, lastDisplays, ct);
        }
        finally
        {
            if (_status is not null)
                _status.Connected = false;
            await stopSync.CancelAsync();
            await sync;
            await management;
        }
    }

    /// <summary>Status reports until the connection fails or the certificate was renewed.</summary>
    async Task<Credentials> ReportAsync(DeviceService.DeviceServiceClient client, StatusCollector collector,
        Validity validity, TimeSpan interval, List<ConnectedDisplay>? lastDisplays, CancellationToken ct)
    {
        while (true)
        {
            // First iteration runs immediately: check the certificate right after connecting.
            var started = DateTime.UtcNow;

            var forced = _cfg.ForceRenew && _lastRenewAttempt is null;
            if ((forced || validity.RenewalDue(DateTimeOffset.UtcNow)) && RenewAttemptAllowed())
            {
                try
                {
                    return await RenewAsync(client, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    _log.LogWarning(
                        "certificate renewal failed: {Error}; retrying in {Minutes} min (valid until {ValidUntil})",
                        Errors.Describe(e), (int)RenewRetry.TotalMinutes, Validity.Format(validity.NotAfter));
                }
            }

            var status = collector.Collect();
            LogDisplayChanges(ref lastDisplays, status.Displays);
            StatusAck ack;
            try
            {
                ack = await client.ReportStatusAsync(new StatusReport
                {
                    DeviceId = _creds.DeviceId,
                    Status = status,
                }, deadline: Deadline(), cancellationToken: ct);
            }
            catch (RpcException e)
            {
                throw new IOException($"status report failed: {Errors.Describe(e)}", e);
            }

            if (ack.Ok)
                _log.LogDebug("status reported");
            else
                _log.LogWarning("worker did not accept status: {Message}", ack.Message);

            var wait = interval - (DateTime.UtcNow - started);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
        }
    }

    bool RenewAttemptAllowed() => _lastRenewAttempt is not { } t || DateTime.UtcNow - t >= RenewRetry;

    /// <summary>
    /// Asks the worker (and through it the master) for a new certificate for the same key and
    /// device ID, and stores it. The old certificate stays accepted until the new one is used.
    /// </summary>
    async Task<Credentials> RenewAsync(DeviceService.DeviceServiceClient client, CancellationToken ct)
    {
        _lastRenewAttempt = DateTime.UtcNow;
        _log.LogInformation("certificate renewal due, requesting a new certificate (device {DeviceId})", _creds.DeviceId);

        RenewCertificateResponse reply;
        try
        {
            reply = await client.RenewCertificateAsync(new RenewCertificateRequest
            {
                DeviceId = _creds.DeviceId,
                CsrPem = _csrPem,
            }, deadline: Deadline(), cancellationToken: ct);
        }
        catch (RpcException e)
        {
            throw new IOException($"renew request failed: {Errors.Describe(e)}", e);
        }

        Validity validity;
        try
        {
            validity = Validity.OfPem(reply.CertificatePem);
        }
        catch (Exception e)
        {
            throw new InvalidDataException($"worker returned an invalid certificate: {e.Message}", e);
        }

        var creds = new Credentials(
            _creds.DeviceId,
            reply.CertificatePem,
            string.IsNullOrEmpty(reply.CaCertificatePem) ? _creds.CaPem : reply.CaCertificatePem);
        _store.WriteCredentials(creds);

        _log.LogInformation("certificate renewed (device {DeviceId}, valid until {ValidUntil})",
            creds.DeviceId, Validity.Format(validity.NotAfter));
        return creds;
    }

    /// <summary>Logs connected displays at startup and whenever a monitor is plugged in / removed.</summary>
    void LogDisplayChanges(ref List<ConnectedDisplay>? last, IList<ConnectedDisplay> current)
    {
        if (last is not null && last.SequenceEqual(current))
            return;
        if (current.Count == 0)
            _log.LogInformation("no display connected");
        foreach (var d in current)
        {
            _log.LogInformation(
                "display {Connector}: {Name} {WidthPx}x{HeightPx} px, {WidthMm}x{HeightMm} mm ({Diagonal}\"), {Orientation}, rotation {Rotation}°",
                d.Connector, d.Name.Length == 0 ? "unknown" : d.Name,
                d.WidthPx, d.HeightPx, d.WidthMm, d.HeightMm,
                d.DiagonalInches.ToString(System.Globalization.CultureInfo.InvariantCulture),
                d.Orientation, d.RotationDegrees);
        }
        last = current.Select(d => d.Clone()).ToList();
    }
}
