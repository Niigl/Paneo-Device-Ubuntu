// Back to a new device: identity, registration, content, everything set by the app and the
// worker settings. Run after the agent stopped, so nothing is written again.

using Paneo.Device.Core.Bluetooth;
using YamlDotNet.RepresentationModel;

namespace Paneo.Device.Core;

public static class FactoryReset
{
    /// <summary>Only files the agent created, the state directory may be shared.</summary>
    static readonly string[] StateFiles =
    [
        "device.key", "device.csr", "registration.json", "device.json", "device.crt", "ca.crt",
        Provisioning.FileName, Provisioning.CaFileName,
    ];

    public static async Task RunAsync(Config cfg, Action<string> log)
    {
        foreach (var name in StateFiles)
            File.Delete(Path.Combine(cfg.StateDir, name));
        new ContentStore(cfg.StateDir).Clear();
        log($"reset: removed keys, certificates, content and app settings in {cfg.StateDir}");

        // Without Bluetooth nobody could set the worker again, so it stays in the file.
        if (cfg.Bluetooth && cfg.ConfigFile is { } path && RemoveWorker(path))
            log($"reset: removed the worker settings from {path} (old file: {path}.bak)");

        if (cfg.Bluetooth && OperatingSystem.IsLinux())
        {
            foreach (var connection in NetworkManager.OwnConnections)
                await NetworkManager.TryRunAsync("nmcli", ["connection", "delete", "id", connection], CancellationToken.None);
        }
    }

    /// <summary>Removes "worker" and "device.name", keeps the rest (comments only in the backup).</summary>
    internal static bool RemoveWorker(string path)
    {
        var yaml = new YamlStream();
        using (var reader = new StringReader(File.ReadAllText(path)))
            yaml.Load(reader);
        if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            return false;

        var changed = root.Children.Remove(new YamlScalarNode("worker"));
        if (root.Children.TryGetValue(new YamlScalarNode("device"), out var node) && node is YamlMappingNode device)
            changed |= device.Children.Remove(new YamlScalarNode("name"));
        if (!changed)
            return false;

        File.Copy(path, path + ".bak", overwrite: true);
        using var text = new StringWriter();
        yaml.Save(text, assignAnchors: false);
        File.WriteAllText(path, text.ToString());
        return true;
    }
}
