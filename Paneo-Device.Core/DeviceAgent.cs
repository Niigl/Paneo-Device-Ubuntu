using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Paneo.Device.Core;

/// <summary>
/// The device agent: registers the device at the worker, waits for approval and then keeps the
/// mTLS gRPC connection (status reports, certificate renewal) until cancelled.
/// </summary>
public static class DeviceAgent
{
    /// <summary>
    /// Exit code for an incomplete/invalid configuration (EX_CONFIG). The systemd unit does
    /// not restart on it (RestartPreventExitStatus=78).
    /// </summary>
    public const int ExitConfig = 78;

    public static string Version { get; } =
        typeof(DeviceAgent).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(DeviceAgent).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>Runs until <paramref name="ct"/> is cancelled or an unrecoverable error occurs.</summary>
    public static async Task RunAsync(Config cfg, ContentStore content, AgentStatus status, ILogger log, CancellationToken ct)
    {
        if (cfg.ConfigFile is { } path)
            log.LogInformation("paneo device agent {Version} starting (config {Config})", Version, path);
        else
            log.LogInformation("paneo device agent {Version} starting (no config file, using parameters/environment)", Version);
        log.LogInformation("configuration: worker {Worker}, grpc {Grpc}, state dir {StateDir}", cfg.WorkerUrl, cfg.GrpcEndpoint, cfg.StateDir);

        var store = Store.Open(cfg.StateDir);
        var deviceName = cfg.DeviceName;

        // 1. Private key + CSR, fingerprint to log
        var identity = Identity.LoadOrCreate(store, deviceName, log);
        log.LogInformation(
            "device fingerprint: {Fingerprint}  (compare this when approving the device; device name {DeviceName}, sha256 {FingerprintSha256})",
            identity.Fingerprint, deviceName, identity.FingerprintFull);

        while (true)
        {
            // 2. Register + wait for approval (skipped if already approved and not expired)
            var stored = store.ReadCredentials();
            Credentials creds;
            if (stored is not null && !CertificateExpired(stored, log))
            {
                log.LogInformation("device already approved (device {DeviceId})", stored.DeviceId);
                creds = stored;
            }
            else
            {
                if (stored is not null)
                {
                    log.LogWarning("device certificate expired, registering again (needs a new approval; device {DeviceId})", stored.DeviceId);
                    store.ClearCredentials();
                }
                using var registrar = new Registrar(cfg, store, identity, log);
                // The player page shows the fingerprint to compare it in the management.
                status.Pending = new PendingApproval(identity.Fingerprint, deviceName);
                creds = await registrar.RunAsync(ct);
                status.Pending = null;
            }

            // 3. mTLS gRPC connection + status + automatic certificate renewal
            var conn = new DeviceConnection(cfg, store, content, identity.KeyPem, identity.CsrPem, creds, log, status);
            switch (await conn.RunAsync(ct))
            {
                case ConnectionEnd.CertificateExpired:
                    log.LogWarning("device certificate expired before it could be renewed");
                    // Next loop iteration clears the credentials and registers again.
                    break;
            }
        }
    }

    static bool CertificateExpired(Credentials creds, ILogger log)
    {
        try
        {
            return Validity.OfPem(creds.CertPem).ExpiredAt(DateTimeOffset.UtcNow);
        }
        catch (Exception e)
        {
            log.LogWarning("stored certificate is invalid: {Error}", Errors.Describe(e));
            return true;
        }
    }
}
