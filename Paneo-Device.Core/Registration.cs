// Registration at the worker HTTP API and polling for approval.
//
// Expected worker endpoints:
//
// POST {worker}/api/devices/register
//   body:     { deviceName, hostname, osName, osVersion, kernelVersion,
//               agentVersion, fingerprint, csr }
//   response: { requestId, pollSecret }
//
// GET {worker}/api/devices/register/{requestId}  (header X-Poll-Secret)
//   response: { status: "pending" | "approved" | "rejected",
//               deviceId?, certificate?, caCertificate?, message? }
//   404 -> request unknown/expired, the device registers again.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Paneo.Device.Core;

internal sealed record RegisterRequest(
    string DeviceName,
    string Hostname,
    string OsName,
    string OsVersion,
    string KernelVersion,
    string AgentVersion,
    string Fingerprint,
    string Csr);

internal sealed record RegisterResponse(string RequestId, string PollSecret);

internal sealed record PollResponse(
    // String ("pending"/"Approved"/...) or numeric enum (0/1/2).
    JsonElement Status,
    string? DeviceId,
    string? Certificate,
    string? CaCertificate,
    string? Message);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(RegisterResponse))]
[JsonSerializable(typeof(PollResponse))]
internal partial class ApiJsonContext : JsonSerializerContext;

internal enum Decision
{
    Pending,
    Approved,
    Rejected,
}

/// <summary>The master rejected the registration: the agent stops.</summary>
public sealed class RegistrationRejectedException(string message) : Exception(message);

public sealed class Registrar : IDisposable
{
    public const string PollSecretHeader = "X-Poll-Secret";

    abstract record PollOutcome
    {
        public sealed record Pending : PollOutcome;
        public sealed record Approved(Credentials Credentials) : PollOutcome;
        public sealed record Rejected(string? Message) : PollOutcome;
        /// <summary>The worker does not know the request (anymore).</summary>
        public sealed record Unknown : PollOutcome;
    }

    readonly Config _cfg;
    readonly Store _store;
    readonly Identity _identity;
    readonly ILogger _log;
    readonly HttpClient _http;

    public Registrar(Config cfg, Store store, Identity identity, ILogger log)
    {
        _cfg = cfg;
        _store = store;
        _identity = identity;
        _log = log;

        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };

        if (cfg.WorkerResolve is var (host, ip))
        {
            handler.ConnectCallback = Tls.ResolvingConnect(host, ip);
            _log.LogInformation("resolving worker host {Host} to fixed IP {Ip}", host, ip);
        }

        System.Security.Cryptography.X509Certificates.X509Certificate2? extraCa = null;
        if (cfg.WorkerCaFile is { } path)
        {
            string pem;
            try
            {
                pem = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                throw new IOException($"cannot read worker CA file {path}: {e.Message}", e);
            }
            try
            {
                extraCa = Tls.CertificateFromPem(pem);
            }
            catch (Exception e)
            {
                throw new InvalidDataException($"invalid worker CA file {path}: {e.Message}", e);
            }
        }
        handler.SslOptions.RemoteCertificateValidationCallback = Tls.SystemTrustPlus(extraCa);

        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"paneo-device/{DeviceAgent.Version}");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Runs registration until the device is approved and returns the credentials.
    /// Resumes a pending registration from the store after a restart.
    /// </summary>
    public async Task<Credentials> RunAsync(CancellationToken ct)
    {
        while (true)
        {
            var reg = _store.ReadRegistration();
            if (reg is not null)
            {
                _log.LogInformation("resuming pending registration {RequestId}", reg.RequestId);
            }
            else
            {
                reg = await RegisterWithRetryAsync(ct);
                _store.WriteRegistration(reg);
            }

            _log.LogInformation(
                "waiting for approval by the master, polling every {Seconds}s (request {RequestId}, fingerprint {Fingerprint})",
                (int)_cfg.PollInterval.TotalSeconds, reg.RequestId, _identity.Fingerprint);

            switch (await PollUntilDecidedAsync(reg, ct))
            {
                case PollOutcome.Approved(var creds):
                    _store.WriteCredentials(creds);
                    _store.ClearRegistration();
                    _log.LogInformation("device approved, certificate stored (device {DeviceId})", creds.DeviceId);
                    return creds;
                case PollOutcome.Rejected(var message):
                    _store.ClearRegistration();
                    throw new RegistrationRejectedException(
                        "registration was rejected by the master" + (message is null ? "" : $": {message}"));
                case PollOutcome.Unknown:
                    _log.LogWarning("worker does not know the registration request {RequestId} anymore, registering again", reg.RequestId);
                    _store.ClearRegistration();
                    break;
            }
        }
    }

    async Task<PendingRegistration> RegisterWithRetryAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (true)
        {
            try
            {
                return await RegisterAsync(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("registration failed: {Error}; retrying in {Seconds}s", Errors.Describe(e), (int)backoff.TotalSeconds);
                await Task.Delay(backoff, ct);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    async Task<PendingRegistration> RegisterAsync(CancellationToken ct)
    {
        var deviceName = _cfg.DeviceName;
        var body = new RegisterRequest(
            deviceName,
            SystemInfo.Hostname(),
            SystemInfo.OsName(),
            SystemInfo.OsVersion(),
            SystemInfo.KernelVersion(),
            DeviceAgent.Version,
            _identity.Fingerprint,
            _identity.CsrPem);

        var url = $"{_cfg.WorkerUrl}/api/devices/register";
        _log.LogInformation("sending registration to worker {Url} (device name {DeviceName})", url, deviceName);

        using var resp = await _http.PostAsJsonAsync(url, body, ApiJsonContext.Default.RegisterRequest, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var text = await SafeText(resp, ct);
            throw new HttpRequestException($"worker answered {(int)resp.StatusCode} {resp.ReasonPhrase}: {text}");
        }

        RegisterResponse r;
        try
        {
            r = await resp.Content.ReadFromJsonAsync(ApiJsonContext.Default.RegisterResponse, ct)
                ?? throw new JsonException("empty response");
            if (string.IsNullOrEmpty(r.RequestId) || string.IsNullOrEmpty(r.PollSecret))
                throw new JsonException("requestId or pollSecret missing");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"invalid registration response: {e.Message}", e);
        }

        _log.LogInformation("registration accepted by worker (request {RequestId})", r.RequestId);
        return new PendingRegistration(r.RequestId, r.PollSecret);
    }

    async Task<PollOutcome> PollUntilDecidedAsync(PendingRegistration reg, CancellationToken ct)
    {
        while (true)
        {
            var started = DateTime.UtcNow;
            try
            {
                var outcome = await PollOnceAsync(reg, ct);
                if (outcome is not PollOutcome.Pending)
                    return outcome;
                _log.LogDebug("still pending");
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("approval poll failed: {Error}", Errors.Describe(e));
            }

            var wait = _cfg.PollInterval - (DateTime.UtcNow - started);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
        }
    }

    async Task<PollOutcome> PollOnceAsync(PendingRegistration reg, CancellationToken ct)
    {
        var url = $"{_cfg.WorkerUrl}/api/devices/register/{Uri.EscapeDataString(reg.RequestId)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(PollSecretHeader, reg.PollSecret);
        using var resp = await _http.SendAsync(request, ct);

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return new PollOutcome.Unknown();
        if (!resp.IsSuccessStatusCode)
        {
            var text = await SafeText(resp, ct);
            throw new HttpRequestException($"worker answered {(int)resp.StatusCode} {resp.ReasonPhrase}: {text}");
        }

        PollResponse r;
        try
        {
            r = await resp.Content.ReadFromJsonAsync(ApiJsonContext.Default.PollResponse, ct)
                ?? throw new JsonException("empty response");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"invalid poll response: {e.Message}", e);
        }

        return ParseStatus(r.Status) switch
        {
            Decision.Pending => new PollOutcome.Pending(),
            Decision.Rejected => new PollOutcome.Rejected(r.Message),
            _ => new PollOutcome.Approved(new Credentials(
                r.DeviceId ?? throw new InvalidDataException("approved without deviceId"),
                r.Certificate ?? throw new InvalidDataException("approved without certificate"),
                r.CaCertificate ?? throw new InvalidDataException("approved without caCertificate"))),
        };
    }

    static async Task<string> SafeText(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch
        {
            return "";
        }
    }

    internal static Decision ParseStatus(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!.ToLowerInvariant() switch
        {
            "pending" or "waiting" => Decision.Pending,
            "approved" => Decision.Approved,
            "rejected" or "notapproved" or "not_approved" or "denied" => Decision.Rejected,
            var other => throw new InvalidDataException($"unknown registration status '{other}'"),
        },
        JsonValueKind.Number => v.TryGetUInt64(out var n) ? n switch
        {
            0 => Decision.Pending,
            1 => Decision.Approved,
            2 => Decision.Rejected,
            _ => throw new InvalidDataException($"unknown registration status {n}"),
        } : throw new InvalidDataException($"unknown registration status {v.GetRawText()}"),
        _ => throw new InvalidDataException($"unexpected registration status {v.GetRawText()}"),
    };
}
