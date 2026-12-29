using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Paneo.Device.Core;

internal static class Program
{
    /// <summary>
    /// Exit code for an incomplete/invalid configuration (EX_CONFIG). The systemd unit does
    /// not restart on it (RestartPreventExitStatus=78).
    /// </summary>
    public const int ExitConfig = 78;

    public static string Version { get; } =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    static async Task<int> Main(string[] args)
    {
        Config cfg;
        LogLevel level;
        try
        {
            cfg = Config.Load(args);
            level = Config.ParseLogLevel(cfg.LogLevel);
        }
        catch (CliExitException e)
        {
            Console.Out.Write(e.Output.EndsWith('\n') ? e.Output : e.Output + "\n");
            return 0;
        }
        catch (ConfigException e)
        {
            Console.Error.WriteLine($"paneo-device: configuration error: {e.Message}");
            return ExitConfig;
        }

        using var loggerFactory = CreateLoggerFactory(level);
        var log = loggerFactory.CreateLogger("paneo_device");

        using var shutdown = new CancellationTokenSource();
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; shutdown.Cancel(); });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; shutdown.Cancel(); });

        try
        {
            await RunAsync(cfg, log, shutdown.Token);
            return 0;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            log.LogInformation("shutting down");
            return 0;
        }
        catch (Exception e)
        {
            log.LogError("{Error}", Errors.Describe(e));
            return 1;
        }
    }

    static ILoggerFactory CreateLoggerFactory(LogLevel level) => LoggerFactory.Create(builder =>
    {
        builder.SetMinimumLevel(level);
        // Keep the noisy framework categories quiet unless explicitly debugging.
        var frameworkLevel = level <= LogLevel.Debug ? level : LogLevel.Warning;
        builder.AddFilter("System", frameworkLevel);
        builder.AddFilter("Microsoft", frameworkLevel);
        builder.AddFilter("Grpc", frameworkLevel);

        // Under systemd the journal adds timestamps itself and understands <N> priority prefixes.
        var underSystemd = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JOURNAL_STREAM"));
        if (underSystemd)
        {
            builder.AddSystemdConsole(o =>
            {
                o.IncludeScopes = false;
                o.UseUtcTimestamp = true;
            });
        }
        else
        {
            builder.AddSimpleConsole(o =>
            {
                o.SingleLine = true;
                o.IncludeScopes = false;
                o.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z' ";
                o.UseUtcTimestamp = true;
                o.ColorBehavior = LoggerColorBehavior.Default;
            });
        }
    });

    static async Task RunAsync(Config cfg, ILogger log, CancellationToken ct)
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
                creds = await registrar.RunAsync(ct);
            }

            // 3. mTLS gRPC connection + status + automatic certificate renewal
            var conn = new DeviceConnection(cfg, store, identity.KeyPem, identity.CsrPem, creds, log);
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
