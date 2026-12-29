// Settings made by the app over Bluetooth. They are kept in <state_dir>/provisioned.yml (same
// layout as config.yml, overrides it), the file of the administrator stays untouched.

using System.Security.Cryptography.X509Certificates;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Paneo.Device.Core;

/// <summary>Null keeps a value, an empty string removes the override again.</summary>
public sealed record ProvisionRequest(
    string? WorkerUrl = null,
    string? GrpcEndpoint = null,
    string? GrpcDomain = null,
    string? Resolve = null,
    string? DeviceName = null,
    string? CaPem = null,
    bool Reregister = false);

internal static class Provisioning
{
    public const string FileName = "provisioned.yml";
    public const string CaFileName = "provisioned-ca.pem";

    /// <summary>Values of <paramref name="top"/> replace those of <paramref name="file"/>.</summary>
    public static FileConfig Overlay(FileConfig file, FileConfig top)
    {
        file.WorkerUrl = top.WorkerUrl ?? file.WorkerUrl;
        file.WorkerGrpcEndpoint = top.WorkerGrpcEndpoint ?? file.WorkerGrpcEndpoint;
        file.WorkerGrpcDomain = top.WorkerGrpcDomain ?? file.WorkerGrpcDomain;
        file.WorkerResolve = top.WorkerResolve ?? file.WorkerResolve;
        file.WorkerCaFile = top.WorkerCaFile ?? file.WorkerCaFile;
        file.DeviceName = top.DeviceName ?? file.DeviceName;
        return file;
    }

    public static FileConfig Read(string stateDir)
    {
        var path = Path.Combine(stateDir, FileName);
        return File.Exists(path) ? Config.ParseFile(File.ReadAllText(path)) : new FileConfig();
    }

    static string? Pick(string? requested, string? current) =>
        requested is null ? current : Config.NonEmpty(requested);

    /// <summary>
    /// Checks the request against the whole configuration (<paramref name="load"/> with the new
    /// overrides) before anything is written.
    /// </summary>
    public static void Save(string stateDir, ProvisionRequest request, Func<FileConfig, Config> load)
    {
        var current = Read(stateDir);
        var caPath = Path.Combine(stateDir, CaFileName);
        var next = new FileConfig
        {
            WorkerUrl = Pick(request.WorkerUrl, current.WorkerUrl),
            WorkerGrpcEndpoint = Pick(request.GrpcEndpoint, current.WorkerGrpcEndpoint),
            WorkerGrpcDomain = Pick(request.GrpcDomain, current.WorkerGrpcDomain),
            WorkerResolve = Pick(request.Resolve, current.WorkerResolve),
            DeviceName = Pick(request.DeviceName, current.DeviceName),
            WorkerCaFile = request.CaPem is null ? current.WorkerCaFile : Config.NonEmpty(request.CaPem) is null ? null : caPath,
        };
        var pem = Config.NonEmpty(request.CaPem);
        if (pem is not null)
            CheckCa(pem);
        load(next);

        Directory.CreateDirectory(stateDir);
        if (pem is not null)
            Write(caPath, pem + "\n");

        var worker = Mapping(
            ("url", next.WorkerUrl), ("grpc_endpoint", next.WorkerGrpcEndpoint), ("grpc_domain", next.WorkerGrpcDomain),
            ("resolve", next.WorkerResolve), ("ca_file", next.WorkerCaFile));
        var root = new YamlMappingNode { { "worker", worker }, { "device", Mapping(("name", next.DeviceName)) } };
        using var yaml = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(yaml, assignAnchors: false);
        Write(Path.Combine(stateDir, FileName), yaml.ToString());
    }

    static void CheckCa(string pem)
    {
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
            throw new ArgumentException("Die Datei enthält einen privaten Schlüssel, nur das CA-Zertifikat senden");
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
        }
        catch (System.Security.Cryptography.CryptographicException e)
        {
            throw new ArgumentException("Kein gültiges Zertifikat im PEM-Format", e);
        }
    }

    static YamlMappingNode Mapping(params (string Key, string? Value)[] entries)
    {
        var node = new YamlMappingNode();
        foreach (var (key, value) in entries)
        {
            if (value is not null)
                node.Add(key, new YamlScalarNode(value) { Style = ScalarStyle.DoubleQuoted });
        }
        return node;
    }

    static void Write(string path, string content)
    {
        File.WriteAllText(path + ".tmp", content);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>The current configuration, replaced when the app changes it.</summary>
public sealed class ConfigHolder
{
    readonly Func<FileConfigOverride?, Config> _load;
    readonly Lock _lock = new();
    TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Config _current;
    bool _reregister;

    internal ConfigHolder(Config current, Func<FileConfigOverride?, Config> load)
    {
        _current = current;
        _load = load;
    }

    public ConfigHolder(string[] args, Config current)
        : this(current, o => Config.Load(args, o?.File)) { }

    public Config Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>Completes with the next change. Read it before <see cref="Current"/> not to miss one.</summary>
    public Task Changed
    {
        get { lock (_lock) return _changed.Task; }
    }

    /// <summary>True once after the app asked to register the device again.</summary>
    public bool TakeReregister()
    {
        lock (_lock)
        {
            var value = _reregister;
            _reregister = false;
            return value;
        }
    }

    public void Apply(ProvisionRequest request)
    {
        TaskCompletionSource changed;
        lock (_lock)
        {
            Provisioning.Save(_current.StateDir, request, file => _load(new FileConfigOverride(file)));
            _current = _load(null);
            _reregister |= request.Reregister;
            changed = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.SetResult();
    }
}

/// <summary>Overrides which are not saved yet.</summary>
internal sealed record FileConfigOverride(FileConfig File);
