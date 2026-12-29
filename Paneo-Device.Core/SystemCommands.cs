// Updates and services. The device decides which commands fit its distribution, the
// management only names the action. No value from the outside ends up in a command line.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Paneo.Device.Core;

internal sealed record PackageUpdate(string Name, string? Current, string Available);

internal static partial class SystemCommands
{
    /// <summary>Services shown in the management. Edit here; names differ between the distributions.</summary>
    static readonly string[] AptServices =
        ["paneo-device", "ssh", "NetworkManager", "systemd-networkd", "systemd-resolved", "systemd-timesyncd", "cron"];
    static readonly string[] DnfServices =
        ["paneo-device", "sshd", "NetworkManager", "systemd-resolved", "chronyd", "crond", "firewalld"];

    /// <summary>Without them the management may lose the device, so they can only be restarted.</summary>
    static readonly HashSet<string> RestartOnly =
        new(StringComparer.Ordinal) { "paneo-device", "NetworkManager", "systemd-networkd", "systemd-resolved" };

    static string[] Services() => PackageManager() == "dnf" ? DnfServices : AptServices;

    internal static string[] AllowedActions(string service) =>
        RestartOnly.Contains(service) ? ["restart"] : ["start", "stop", "restart"];

    const string UpgradeUnit = "paneo-upgrade";
    const string UpgradeLog = "/run/paneo-upgrade.log";

    static string? PackageManager() =>
        File.Exists("/usr/bin/apt-get") ? "apt" : File.Exists("/usr/bin/dnf") ? "dnf" : null;

    static Task SendOsAsync(SessionChannel channel) => channel.SendAsync(new
    {
        type = "os",
        name = SystemInfo.OsName(),
        version = SystemInfo.OsVersion(),
        packageManager = PackageManager(),
        root = Environment.IsPrivilegedProcess,
    });

    static async Task<string> RequirePackageManagerAsync(SessionChannel channel)
    {
        await SendOsAsync(channel);
        if (!Environment.IsPrivilegedProcess)
            throw new InvalidOperationException("Der Agent läuft nicht als root");
        return PackageManager() ?? throw new InvalidOperationException("Weder apt noch dnf gefunden");
    }

    public static async Task CheckUpdatesAsync(SessionChannel channel, CancellationToken ct)
    {
        var manager = await RequirePackageManagerAsync(channel);
        List<PackageUpdate> packages;
        if (manager == "apt")
        {
            var update = await RunAsync(channel, "apt-get", ["update"], echo: true, ct);
            if (update.Code != 0)
                throw new IOException($"apt-get update ist fehlgeschlagen (Exit {update.Code})");
            var list = await RunAsync(channel, "apt", ["list", "--upgradable"], echo: false, ct);
            if (list.Code != 0)
                throw new IOException($"apt list ist fehlgeschlagen (Exit {list.Code})");
            packages = ParseApt(list.Output);
        }
        else
        {
            var check = await RunAsync(channel, "dnf", ["check-update"], echo: true, ct);
            // 100 = updates available
            if (check.Code is not (0 or 100))
                throw new IOException($"dnf check-update ist fehlgeschlagen (Exit {check.Code})");
            packages = check.Code == 100 ? ParseDnf(check.Output) : [];
        }

        await channel.SendAsync(new { type = "packages", items = packages });
        await channel.SendAsync(new { type = "exit", code = 0 });
    }

    public static async Task UpgradeAsync(SessionChannel channel, CancellationToken ct)
    {
        var manager = await RequirePackageManagerAsync(channel);
        string[] command = manager == "apt"
            ? ["/usr/bin/apt-get", "-y", "--with-new-pkgs", "-o", "Dpkg::Options::=--force-confdef",
                "-o", "Dpkg::Options::=--force-confold", "upgrade"]
            : ["/usr/bin/dnf", "-y", "upgrade"];

        // Never interrupted: a package manager killed half way leaves a broken system.
        var code = Directory.Exists("/run/systemd/system")
            ? await UpgradeInUnitAsync(channel, command, ct)
            : (await RunAsync(channel, command[0], command[1..], echo: true, ct, keepRunning: true)).Code;
        await channel.SendAsync(new { type = "exit", code });
    }

    /// <summary>
    /// Runs the upgrade as its own systemd unit, so it survives a restart of the agent (e.g. by an
    /// updated library) and a closed browser. The output goes to a file which is followed here.
    /// </summary>
    static async Task<int> UpgradeInUnitAsync(SessionChannel channel, string[] command, CancellationToken ct)
    {
        var active = await RunAsync(channel, "systemctl", ["is-active", "--quiet", UpgradeUnit], echo: false, ct);
        if (active.Code == 0)
            throw new InvalidOperationException("Auf diesem Gerät läuft bereits ein Upgrade");

        File.Delete(UpgradeLog);
        var run = RunAsync(channel, "systemd-run",
            [
                $"--unit={UpgradeUnit}", "--collect", "--wait", "--quiet",
                "--setenv=DEBIAN_FRONTEND=noninteractive", "--setenv=LC_ALL=C.UTF-8",
                $"--property=StandardOutput=truncate:{UpgradeLog}", "--property=StandardError=inherit",
                .. command,
            ], echo: true, ct, keepRunning: true);

        long position = 0;
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var done = run.IsCompleted;
            if (File.Exists(UpgradeLog))
            {
                await using var file = new FileStream(UpgradeLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                file.Position = position;
                int n;
                while ((n = await file.ReadAsync(buffer, ct)) > 0)
                    await channel.SendAsync(buffer.AsMemory(0, n));
                position = file.Position;
            }
            if (done)
                return (await run).Code;
            await Task.Delay(500, ct);
        }
    }

    public static async Task ServicesAsync(SessionChannel channel, CancellationToken ct)
    {
        await SendOsAsync(channel);
        await SendServicesAsync(channel, ct);
        await channel.SendAsync(new { type = "exit", code = 0 });
    }

    public static async Task ServiceActionAsync(SessionChannel channel, string service, string action, CancellationToken ct)
    {
        // Only the listed services and actions, whatever the management sends.
        if (!Services().Contains(service, StringComparer.Ordinal) || !AllowedActions(service).Contains(action, StringComparer.Ordinal))
            throw new InvalidOperationException($"'{action}' ist für den Service '{service}' nicht erlaubt");
        if (!Environment.IsPrivilegedProcess)
            throw new InvalidOperationException("Der Agent läuft nicht als root");

        if (RestartOnly.Contains(service))
        {
            // The restart may cut this connection (or end the agent): answer first, do not wait for it.
            await channel.SendAsync(new { type = "notice", message = $"Neustart von {service} ausgelöst, die Verbindung kann kurz abbrechen." });
            await channel.SendAsync(new { type = "exit", code = 0 });
            await Task.Delay(500, ct);
            await RunAsync(channel, "systemctl", ["restart", "--no-block", service], echo: false, ct, keepRunning: true);
            return;
        }

        var result = await RunAsync(channel, "systemctl", [action, service], echo: false, ct, keepRunning: true, includeErrors: true);
        if (result.Code != 0)
            await channel.SendAsync(new { type = "error", message = $"systemctl {action} {service}: {result.Output.Trim()} (Exit {result.Code})" });
        // The new state, also after a failure.
        await SendServicesAsync(channel, ct);
        await channel.SendAsync(new { type = "exit", code = result.Code });
    }

    static async Task SendServicesAsync(SessionChannel channel, CancellationToken ct)
    {
        var services = new List<object>();
        foreach (var name in Services())
        {
            var state = await RunAsync(channel, "systemctl", ["is-active", name], echo: false, ct);
            var status = await RunAsync(channel, "systemctl",
                ["status", name, "--no-pager", "--full", "--lines=20"], echo: false, ct, includeErrors: true);
            // 4 = no such unit
            var missing = status.Code == 4;
            services.Add(new
            {
                name,
                state = missing ? "not-found" : state.Output.Trim(),
                output = status.Output,
                actions = missing ? [] : AllowedActions(name),
            });
        }
        await channel.SendAsync(new { type = "services", items = services });
    }

    /// <summary>
    /// Runs a command. With <paramref name="echo"/> its output is streamed to the session,
    /// the returned output is stdout (plus stderr with <paramref name="includeErrors"/>).
    /// </summary>
    static async Task<(int Code, string Output)> RunAsync(SessionChannel channel, string file, string[] args, bool echo,
        CancellationToken ct, bool keepRunning = false, bool includeErrors = false)
    {
        var start = new ProcessStartInfo(file, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        start.Environment["LC_ALL"] = "C.UTF-8";
        start.Environment["DEBIAN_FRONTEND"] = "noninteractive";

        using var process = Process.Start(start) ?? throw new IOException($"{file} konnte nicht gestartet werden");
        process.StandardInput.Close();
        var output = new StringBuilder();

        async Task Pump(StreamReader reader, bool keep)
        {
            var buffer = new char[4096];
            int n;
            // Read to the end even if nobody listens any more, a full pipe would block the command.
            while ((n = await reader.ReadAsync(buffer)) > 0)
            {
                if (keep)
                {
                    lock (output)
                        output.Append(buffer, 0, n);
                }
                if (echo && !ct.IsCancellationRequested)
                {
                    try { await channel.SendAsync(Encoding.UTF8.GetBytes(buffer, 0, n)); }
                    catch (Exception) when (keepRunning) { }
                }
            }
        }

        try
        {
            await Task.WhenAll(Pump(process.StandardOutput, true), Pump(process.StandardError, includeErrors))
                .WaitAsync(keepRunning ? CancellationToken.None : ct);
            await process.WaitForExitAsync(keepRunning ? CancellationToken.None : ct);
        }
        catch (OperationCanceledException) when (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, output.ToString());
    }

    /// <summary>"name/suite 1.2-3 amd64 [upgradable from: 1.2-2]"</summary>
    internal static List<PackageUpdate> ParseApt(string output) =>
        output.Split('\n')
            .Select(line => AptLine().Match(line.TrimEnd()))
            .Where(m => m.Success)
            .Select(m => new PackageUpdate(m.Groups["name"].Value, m.Groups["current"].Value, m.Groups["available"].Value))
            .ToList();

    /// <summary>"name.arch   1.2-3.fc41   updates", followed by an optional list of obsoletes.</summary>
    internal static List<PackageUpdate> ParseDnf(string output) =>
        output.Split('\n')
            .TakeWhile(line => !line.StartsWith("Obsoleting", StringComparison.Ordinal))
            .Select(line => DnfLine().Match(line.TrimEnd()))
            .Where(m => m.Success)
            .Select(m => new PackageUpdate(m.Groups["name"].Value, null, m.Groups["available"].Value))
            .ToList();

    [GeneratedRegex(@"^(?<name>[^/\s]+)/\S+\s+(?<available>\S+)\s+\S+\s+\[upgradable from: (?<current>[^\]]+)\]$")]
    private static partial Regex AptLine();

    [GeneratedRegex(@"^(?<name>\S+\.[A-Za-z0-9_]+)\s+(?<available>\S*\d\S*)\s+\S+$")]
    private static partial Regex DnfLine();
}
