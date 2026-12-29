// Agent configuration.
//
// Sources, later ones win:
// 1. built-in defaults
// 2. config file (/etc/paneo/config.yml, or --config / PANEO_CONFIG)
// 3. environment variables (PANEO_*)
// 4. command line parameters

using System.Net;
using Microsoft.Extensions.Logging;
using YamlDotNet.RepresentationModel;

namespace Paneo.Device.Core;

/// <summary>Invalid or incomplete configuration (process exits with <see cref="DeviceAgent.ExitConfig"/>).</summary>
public sealed class ConfigException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Thrown for <c>--help</c> / <c>--version</c>: print the text and exit with 0.</summary>
public sealed class CliExitException(string output) : Exception(output)
{
    public string Output { get; } = output;
}

/// <summary>Final, merged configuration.</summary>
public sealed record Config
{
    /// <summary>
    /// Linux: /etc/paneo/config.yml. Windows (development/testing): config.yml next to the executable.
    /// </summary>
    public static string DefaultConfigPath { get; } = OperatingSystem.IsWindows()
        ? Path.Combine(AppContext.BaseDirectory, "config.yml")
        : "/etc/paneo/config.yml";

    /// <summary>File the configuration was read from (null = no file).</summary>
    public string? ConfigFile { get; init; }
    public required string WorkerUrlRaw { get; init; }
    public required string GrpcEndpoint { get; init; }
    public string? GrpcDomain { get; init; }
    public string? WorkerCaFile { get; init; }
    public (string Host, IPAddress Ip)? WorkerResolve { get; init; }
    public required string StateDir { get; init; }
    public string? DeviceNameOverride { get; init; }
    public ulong PollIntervalSecs { get; init; } = 5;
    public ulong StatusIntervalSecs { get; init; } = 30;
    public string LogLevel { get; init; } = "info";
    public bool ForceRenew { get; init; }
    /// <summary>Open the player page in a full screen browser (with sound) when the agent starts.</summary>
    public bool OpenPlayer { get; init; }
    /// <summary>Setup by the app over Bluetooth LE (Linux).</summary>
    public bool Bluetooth { get; init; }
    /// <summary>Bluetooth only exists on Linux.</summary>
    public bool BluetoothActive => Bluetooth && OperatingSystem.IsLinux();
    /// <summary>BCM number of the reset switch, null = no switch (Linux).</summary>
    public int? GpioResetPin { get; init; }
    public ulong GpioHoldSeconds { get; init; } = 5;
    /// <summary>False only with <see cref="Bluetooth"/>, while the worker is still to be set up.</summary>
    public bool IsComplete => WorkerUrlRaw.Length > 0 && GrpcEndpoint.Length > 0;

    /// <summary>Default address of the local HTTP API (only reachable from the device itself).</summary>
    public const string DefaultHttpListen = "http://localhost:5080";

    /// <summary>Address(es) the local HTTP API listens on, separated by ";".</summary>
    public string HttpListen { get; init; } = DefaultHttpListen;

    public string WorkerUrl => WorkerUrlRaw.TrimEnd('/');
    public string DeviceName => DeviceNameOverride ?? SystemInfo.Hostname();
    public TimeSpan PollInterval => TimeSpan.FromSeconds(Math.Max(1UL, PollIntervalSecs));
    public TimeSpan StatusInterval => TimeSpan.FromSeconds(Math.Max(1UL, StatusIntervalSecs));

    /// <summary>Parses the command line, reads the config file and merges everything.</summary>
    public static Config Load(string[] args) => Load(args, null);

    /// <param name="provisioned">Overrides of the app, default: the saved ones of the state directory.</param>
    internal static Config Load(string[] args, FileConfig? provisioned)
    {
        var cli = Cli.Parse(args, Environment.GetEnvironmentVariable);
        var (file, path) = ReadFile(cli.Config);
        var stateDir = NonEmpty(cli.StateDir) ?? NonEmpty(file.DeviceStateDir) ?? DefaultStateDir();
        return Merge(cli, Provisioning.Overlay(file, provisioned ?? Provisioning.Read(stateDir)), path);
    }

    internal static Config Merge(Cli cli, FileConfig file, string? configFile)
    {
        var source = configFile ?? DefaultConfigPath;

        var bluetooth = cli.Bluetooth ?? file.Bluetooth ?? false;
        // With Bluetooth the app can set the worker later.
        var workerUrl = NonEmpty(cli.WorkerUrl) ?? NonEmpty(file.WorkerUrl)
            ?? (bluetooth ? "" : null) ?? throw new ConfigException($"worker URL missing: set worker.url in {source} (or --worker-url / PANEO_WORKER_URL)");
        var grpcEndpoint = NonEmpty(cli.GrpcEndpoint) ?? NonEmpty(file.WorkerGrpcEndpoint)
            ?? (bluetooth ? "" : null) ?? throw new ConfigException($"gRPC endpoint missing: set worker.grpc_endpoint in {source} (or --grpc-endpoint / PANEO_GRPC_ENDPOINT)");

        var resolve = NonEmpty(cli.WorkerResolve) ?? NonEmpty(file.WorkerResolve);

        var cfg = new Config
        {
            ConfigFile = configFile,
            WorkerUrlRaw = workerUrl,
            GrpcEndpoint = grpcEndpoint,
            GrpcDomain = NonEmpty(cli.GrpcDomain) ?? NonEmpty(file.WorkerGrpcDomain),
            WorkerCaFile = NonEmpty(cli.WorkerCaFile) ?? NonEmpty(file.WorkerCaFile),
            WorkerResolve = resolve is null ? null : ParseResolve(resolve),
            StateDir = NonEmpty(cli.StateDir) ?? NonEmpty(file.DeviceStateDir) ?? DefaultStateDir(),
            DeviceNameOverride = NonEmpty(cli.DeviceName) ?? NonEmpty(file.DeviceName),
            PollIntervalSecs = cli.PollIntervalSecs ?? file.PollSeconds ?? 5,
            StatusIntervalSecs = cli.StatusIntervalSecs ?? file.StatusSeconds ?? 30,
            LogLevel = NonEmpty(cli.LogLevel) ?? NonEmpty(file.LogLevel) ?? "info",
            ForceRenew = cli.ForceRenew,
            OpenPlayer = cli.OpenPlayer ?? file.OpenPlayer ?? false,
            Bluetooth = bluetooth,
            GpioResetPin = file.GpioResetPin is not { } pin ? null
                : pin <= 53 ? (int)pin : throw new ConfigException($"gpio.reset_pin: expected a BCM number from 0 to 53 (got {pin})"),
            GpioHoldSeconds = Math.Clamp(file.GpioHoldSeconds ?? 5, 1, 60),
            HttpListen = NonEmpty(cli.HttpListen) ?? NonEmpty(file.HttpListen) ?? DefaultHttpListen,
        };

        foreach (var (name, url) in new[] { ("worker.url", cfg.WorkerUrlRaw), ("worker.grpc_endpoint", cfg.GrpcEndpoint) })
        {
            if (url.Length > 0 && !(url.StartsWith("https://", StringComparison.Ordinal) || url.StartsWith("http://", StringComparison.Ordinal)))
                throw new ConfigException($"{name} must start with https:// (got '{url}')");
        }
        foreach (var url in cfg.HttpListen.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!(url.StartsWith("https://", StringComparison.Ordinal) || url.StartsWith("http://", StringComparison.Ordinal)))
                throw new ConfigException($"http.listen must start with http:// or https:// (got '{url}')");
        }
        _ = ParseLogLevel(cfg.LogLevel);
        return cfg;
    }

    /// <summary>"error", "warn", "info", "debug", "trace" (also "warning", "off").</summary>
    public static LogLevel ParseLogLevel(string value) => value.Trim().ToLowerInvariant() switch
    {
        "trace" => Microsoft.Extensions.Logging.LogLevel.Trace,
        "debug" => Microsoft.Extensions.Logging.LogLevel.Debug,
        "info" or "information" => Microsoft.Extensions.Logging.LogLevel.Information,
        "warn" or "warning" => Microsoft.Extensions.Logging.LogLevel.Warning,
        "error" => Microsoft.Extensions.Logging.LogLevel.Error,
        "off" or "none" => Microsoft.Extensions.Logging.LogLevel.None,
        _ => throw new ConfigException($"invalid log level '{value}' (expected error, warn, info, debug or trace)"),
    };

    /// <summary>Reads the given file, or the default one if it exists.</summary>
    static (FileConfig File, string? Path) ReadFile(string? explicitPath)
    {
        var path = NonEmpty(explicitPath);
        if (path is null)
        {
            if (!File.Exists(DefaultConfigPath))
                return (new FileConfig(), null);
            path = DefaultConfigPath;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e)
        {
            throw new ConfigException($"cannot read config file {path}: {e.Message}", e);
        }

        try
        {
            return (ParseFile(text), path);
        }
        catch (Exception e)
        {
            throw new ConfigException($"invalid config file {path}: {e.Message}", e);
        }
    }

    /// <summary>Linux: /var/lib/paneo-device. Windows: %LOCALAPPDATA%/paneo-device (survives rebuilds).</summary>
    internal static string DefaultStateDir() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "paneo-device")
        : "/var/lib/paneo-device";

    internal static string? NonEmpty(string? value)
    {
        var v = value?.Trim();
        return string.IsNullOrEmpty(v) ? null : v;
    }

    static (string, IPAddress) ParseResolve(string value)
    {
        var idx = value.IndexOf('=');
        if (idx < 0)
            throw new ConfigException("worker resolve: expected HOST=IP");
        var ip = value[(idx + 1)..].Trim();
        if (!IPAddress.TryParse(ip, out var addr))
            throw new ConfigException($"worker resolve: invalid IP '{ip}'");
        return (value[..idx].Trim(), addr);
    }

    // --- config file ------------------------------------------------------

    /// <summary>Parses the YAML layout of /etc/paneo/config.yml. Every field is optional, unknown keys are rejected.</summary>
    internal static FileConfig ParseFile(string text)
    {
        var file = new FileConfig();

        // An empty file (or only comments) is a valid, empty configuration.
        if (text.Split('\n').All(l => l.Trim().Length == 0 || l.TrimStart().StartsWith('#')))
            return file;

        var yaml = new YamlStream();
        using (var reader = new StringReader(text))
            yaml.Load(reader);
        if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is YamlScalarNode { Value: null or "" })
            return file;

        var root = AsMapping(yaml.Documents[0].RootNode, "top level");
        foreach (var (key, value) in Entries(root))
        {
            switch (key)
            {
                case "worker":
                    foreach (var (k, v) in Entries(AsMapping(value, "worker")))
                    {
                        switch (k)
                        {
                            case "url": file.WorkerUrl = Scalar(v, "worker.url"); break;
                            case "grpc_endpoint": file.WorkerGrpcEndpoint = Scalar(v, "worker.grpc_endpoint"); break;
                            case "grpc_domain": file.WorkerGrpcDomain = Scalar(v, "worker.grpc_domain"); break;
                            case "ca_file": file.WorkerCaFile = Scalar(v, "worker.ca_file"); break;
                            case "resolve": file.WorkerResolve = Scalar(v, "worker.resolve"); break;
                            default: throw Unknown($"worker.{k}");
                        }
                    }
                    break;
                case "device":
                    foreach (var (k, v) in Entries(AsMapping(value, "device")))
                    {
                        switch (k)
                        {
                            case "name": file.DeviceName = Scalar(v, "device.name"); break;
                            case "state_dir": file.DeviceStateDir = Scalar(v, "device.state_dir"); break;
                            default: throw Unknown($"device.{k}");
                        }
                    }
                    break;
                case "intervals":
                    foreach (var (k, v) in Entries(AsMapping(value, "intervals")))
                    {
                        switch (k)
                        {
                            case "poll_seconds": file.PollSeconds = UInt(v, "intervals.poll_seconds"); break;
                            case "status_seconds": file.StatusSeconds = UInt(v, "intervals.status_seconds"); break;
                            default: throw Unknown($"intervals.{k}");
                        }
                    }
                    break;
                case "http":
                    foreach (var (k, v) in Entries(AsMapping(value, "http")))
                    {
                        switch (k)
                        {
                            case "listen": file.HttpListen = Scalar(v, "http.listen"); break;
                            default: throw Unknown($"http.{k}");
                        }
                    }
                    break;
                case "player":
                    foreach (var (k, v) in Entries(AsMapping(value, "player")))
                    {
                        switch (k)
                        {
                            case "open_browser": file.OpenPlayer = Bool(v, "player.open_browser"); break;
                            default: throw Unknown($"player.{k}");
                        }
                    }
                    break;
                case "bluetooth":
                    foreach (var (k, v) in Entries(AsMapping(value, "bluetooth")))
                    {
                        switch (k)
                        {
                            case "enabled": file.Bluetooth = Bool(v, "bluetooth.enabled"); break;
                            default: throw Unknown($"bluetooth.{k}");
                        }
                    }
                    break;
                case "gpio":
                    foreach (var (k, v) in Entries(AsMapping(value, "gpio")))
                    {
                        switch (k)
                        {
                            case "reset_pin": file.GpioResetPin = UInt(v, "gpio.reset_pin"); break;
                            case "hold_seconds": file.GpioHoldSeconds = UInt(v, "gpio.hold_seconds"); break;
                            default: throw Unknown($"gpio.{k}");
                        }
                    }
                    break;
                case "log_level":
                    file.LogLevel = Scalar(value, "log_level");
                    break;
                default:
                    throw Unknown(key);
            }
        }
        return file;
    }

    static ConfigException Unknown(string key) => new($"unknown field '{key}'");

    static IEnumerable<(string Key, YamlNode Value)> Entries(YamlMappingNode? node) =>
        node is null ? [] : node.Children.Select(kv => (Scalar(kv.Key, "key") ?? "", kv.Value));

    /// <summary>A mapping, or null for an empty section (e.g. "device:" with only comments below).</summary>
    static YamlMappingNode? AsMapping(YamlNode node, string name) => node switch
    {
        YamlMappingNode m => m,
        YamlScalarNode { Value: null or "" or "~" or "null" } => null,
        _ => throw new ConfigException($"{name}: expected a mapping"),
    };

    static string? Scalar(YamlNode node, string name) => node switch
    {
        YamlScalarNode { Style: not (YamlDotNet.Core.ScalarStyle.SingleQuoted or YamlDotNet.Core.ScalarStyle.DoubleQuoted), Value: "~" or "null" or "" } => null,
        YamlScalarNode s => s.Value,
        _ => throw new ConfigException($"{name}: expected a value"),
    };

    static bool? Bool(YamlNode node, string name)
    {
        var s = Scalar(node, name);
        if (s is null)
            return null;
        return bool.TryParse(s, out var v) ? v : throw new ConfigException($"{name}: expected true or false (got '{s}')");
    }

    static ulong? UInt(YamlNode node, string name)
    {
        var s = Scalar(node, name);
        if (s is null)
            return null;
        return ulong.TryParse(s, out var v) ? v : throw new ConfigException($"{name}: expected a positive number (got '{s}')");
    }
}

/// <summary>Values from the config file (all optional).</summary>
internal sealed class FileConfig
{
    public string? WorkerUrl { get; set; }
    public string? WorkerGrpcEndpoint { get; set; }
    public string? WorkerGrpcDomain { get; set; }
    public string? WorkerCaFile { get; set; }
    public string? WorkerResolve { get; set; }
    public string? DeviceName { get; set; }
    public string? DeviceStateDir { get; set; }
    public ulong? PollSeconds { get; set; }
    public ulong? StatusSeconds { get; set; }
    public string? LogLevel { get; set; }
    public string? HttpListen { get; set; }
    public bool? OpenPlayer { get; set; }
    public bool? Bluetooth { get; set; }
    public ulong? GpioResetPin { get; set; }
    public ulong? GpioHoldSeconds { get; set; }
}

/// <summary>Command line parameters, each with an environment variable fallback.</summary>
internal sealed class Cli
{
    public string? Config { get; private set; }
    public string? WorkerUrl { get; private set; }
    public string? GrpcEndpoint { get; private set; }
    public string? GrpcDomain { get; private set; }
    public string? WorkerCaFile { get; private set; }
    public string? WorkerResolve { get; private set; }
    public string? StateDir { get; private set; }
    public string? DeviceName { get; private set; }
    public ulong? PollIntervalSecs { get; private set; }
    public ulong? StatusIntervalSecs { get; private set; }
    public string? LogLevel { get; private set; }
    public bool ForceRenew { get; private set; }
    public string? HttpListen { get; private set; }
    public bool? OpenPlayer { get; private set; }
    public bool? Bluetooth { get; private set; }

    sealed record Option(string Name, string Env, string Help, Action<Cli, string> Set, bool Flag = false, bool Hidden = false);

    static readonly Option[] Options =
    [
        new("--config", "PANEO_CONFIG",
            "Config file (YAML). A missing default file is fine; a missing explicit one is an error.",
            (c, v) => c.Config = v),
        new("--worker-url", "PANEO_WORKER_URL",
            "Base URL of the worker HTTP API (registration + approval polling), e.g. https://worker.example.com:7098",
            (c, v) => c.WorkerUrl = v),
        new("--grpc-endpoint", "PANEO_GRPC_ENDPOINT",
            "gRPC endpoint of the worker used after approval (mTLS), e.g. https://worker.example.com:7052",
            (c, v) => c.GrpcEndpoint = v),
        new("--grpc-domain", "PANEO_GRPC_DOMAIN",
            "Overrides the TLS server name used to verify the worker's gRPC certificate (defaults to the host of --grpc-endpoint).",
            (c, v) => c.GrpcDomain = v),
        new("--worker-ca-file", "PANEO_WORKER_CA_FILE",
            "Optional PEM file with an extra CA to trust for the worker HTTP API (e.g. when the worker uses a self-signed certificate).",
            (c, v) => c.WorkerCaFile = v),
        new("--worker-resolve", "PANEO_WORKER_RESOLVE",
            "Resolves a host name of --worker-url to a fixed IP (like curl --resolve), e.g. \"localhost=172.20.224.1\". TLS still verifies the certificate against the host name.",
            (c, v) => c.WorkerResolve = v),
        new("--state-dir", "PANEO_STATE_DIR",
            "Directory where key, CSR, registration state and certificates are kept.",
            (c, v) => c.StateDir = v),
        new("--device-name", "PANEO_DEVICE_NAME",
            "Device name sent to the worker (defaults to the hostname).",
            (c, v) => c.DeviceName = v),
        new("--poll-interval-secs", "PANEO_POLL_INTERVAL",
            "Seconds between approval polls (default 5).",
            (c, v) => c.PollIntervalSecs = ParseUInt("--poll-interval-secs", v)),
        new("--status-interval-secs", "PANEO_STATUS_INTERVAL",
            "Seconds between status reports over gRPC (default 30).",
            (c, v) => c.StatusIntervalSecs = ParseUInt("--status-interval-secs", v)),
        new("--log-level", "PANEO_LOG_LEVEL",
            "Log level: error, warn, info, debug or trace.",
            (c, v) => c.LogLevel = v),
        new("--http-listen", "PANEO_HTTP_LISTEN",
            $"Address(es) of the local HTTP API, separated by ';' (default {Paneo.Device.Core.Config.DefaultHttpListen}).",
            (c, v) => c.HttpListen = v),
        new("--open-player", "PANEO_OPEN_PLAYER",
            "Open the player in a full screen browser with sound when the agent starts.",
            (c, v) => c.OpenPlayer = ParseBool("--open-player", v), Flag: true),
        new("--bluetooth", "PANEO_BLUETOOTH",
            "Setup by the app over Bluetooth LE (Linux).",
            (c, v) => c.Bluetooth = ParseBool("--bluetooth", v), Flag: true),
        new("--force-renew", "PANEO_FORCE_RENEW",
            "Testing only: renew the certificate once right after connecting, even if not due yet.",
            (c, v) => c.ForceRenew = ParseBool("--force-renew", v), Flag: true, Hidden: true),
    ];

    public static Cli Parse(string[] args, Func<string, string?> env)
    {
        var cli = new Cli();

        // Environment first, command line parameters override it.
        foreach (var opt in Options)
        {
            var value = env(opt.Env);
            if (!string.IsNullOrEmpty(value))
                opt.Set(cli, value);
        }

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help")
                throw new CliExitException(HelpText());
            if (arg is "-V" or "--version")
                throw new CliExitException($"paneo-device {DeviceAgent.Version}");

            var name = arg;
            string? inline = null;
            var eq = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 0)
            {
                name = arg[..eq];
                inline = arg[(eq + 1)..];
            }

            var opt = Options.FirstOrDefault(o => o.Name == name)
                ?? throw new ConfigException($"unexpected argument '{arg}' (see --help)");

            if (opt.Flag)
            {
                opt.Set(cli, inline ?? "true");
                continue;
            }

            var value = inline;
            if (value is null)
            {
                if (i + 1 >= args.Length)
                    throw new ConfigException($"a value is required for '{opt.Name}'");
                value = args[++i];
            }
            opt.Set(cli, value);
        }
        return cli;
    }

    static ulong ParseUInt(string name, string value) =>
        ulong.TryParse(value.Trim(), out var v) ? v : throw new ConfigException($"invalid value '{value}' for '{name}': expected a positive number");

    static bool ParseBool(string name, string value) => value.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" or "" => false,
        _ => throw new ConfigException($"invalid value '{value}' for '{name}': expected true or false"),
    };

    static string HelpText()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Paneo device agent: registers the device at the worker, waits for approval");
        sb.AppendLine("and then keeps an mTLS gRPC connection to the worker. Serves a local HTTP API.");
        sb.AppendLine();
        sb.AppendLine("Usage: paneo-device [OPTIONS]");
        sb.AppendLine();
        sb.AppendLine("Options:");
        foreach (var opt in Options.Where(o => !o.Hidden))
        {
            sb.AppendLine($"      {opt.Name}{(opt.Flag ? "" : " <VALUE>")}");
            sb.AppendLine($"          {opt.Help}");
            sb.AppendLine($"          [env: {opt.Env}=]");
        }
        sb.AppendLine("  -h, --help");
        sb.AppendLine("          Print help");
        sb.AppendLine("  -V, --version");
        sb.AppendLine("          Print version");
        return sb.ToString();
    }
}
