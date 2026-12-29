// WLAN and LAN settings through NetworkManager (Raspberry Pi OS, Ubuntu desktop). The connections
// are written as key files, so the WLAN password never appears on a command line.

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Paneo.Device.Core.Bluetooth;

internal sealed record WifiRequest(string Ssid, string? Password, bool Hidden = false, string? Country = null, bool Wpa3 = false);

internal sealed record LanRequest(string Mode, string? Address = null, string? Gateway = null, string[]? Dns = null, string? Interface = null);

internal sealed record WifiNetwork(string Ssid, int Signal, string Security, bool Active);

internal static partial class NetworkManager
{
    const string Folder = "/etc/NetworkManager/system-connections";
    const string WifiName = "paneo-wifi";
    const string LanName = "paneo-lan";
    public static readonly string[] OwnConnections = [WifiName, LanName];

    internal static string WifiProfile(WifiRequest wifi)
    {
        var ssid = Encoding.UTF8.GetBytes(wifi.Ssid ?? "");
        if (ssid.Length is < 1 or > 32)
            throw new ArgumentException("Der WLAN-Name muss 1 bis 32 Byte lang sein");
        var password = string.IsNullOrEmpty(wifi.Password) ? null : wifi.Password;
        if (password is not null && (password.Length is < 8 or > 64 || password.Any(char.IsControl)))
            throw new ArgumentException("Das WLAN-Passwort muss 8 bis 64 Zeichen lang sein");

        var text = new StringBuilder($"[connection]\nid={WifiName}\ntype=wifi\nautoconnect-priority=100\n\n")
            // As a byte list any name is unambiguous.
            .Append($"[wifi]\nmode=infrastructure\nssid={string.Concat(ssid.Select(b => $"{b};"))}\n");
        if (wifi.Hidden)
            text.Append("hidden=true\n");
        if (password is not null)
            text.Append($"\n[wifi-security]\nkey-mgmt={(wifi.Wpa3 ? "sae" : "wpa-psk")}\npsk={Escape(password)}\n");
        return text.Append("\n[ipv4]\nmethod=auto\n\n[ipv6]\nmethod=auto\n").ToString();
    }

    internal static string LanProfile(LanRequest lan, string device)
    {
        if (!InterfaceName().IsMatch(device))
            throw new ArgumentException("Ungültiger Schnittstellenname");
        var text = new StringBuilder(
            $"[connection]\nid={LanName}\ntype=ethernet\ninterface-name={device}\nautoconnect-priority=100\n\n[ethernet]\n\n[ipv4]\n");
        switch (lan.Mode)
        {
            case "dhcp":
                text.Append("method=auto\n");
                break;
            case "static":
                var parts = (lan.Address ?? "").Split('/');
                if (parts.Length != 2 || !int.TryParse(parts[1], out var prefix) || prefix is < 1 or > 32)
                    throw new ArgumentException("Adresse im Format 192.168.1.20/24 angeben");
                var address = $"{IPv4(parts[0])}/{prefix}";
                var gateway = string.IsNullOrWhiteSpace(lan.Gateway) ? "" : $",{IPv4(lan.Gateway)}";
                text.Append($"method=manual\naddress1={address}{gateway}\n");
                break;
            default:
                throw new ArgumentException("mode muss dhcp oder static sein");
        }
        if (lan.Dns is { Length: > 0 })
            text.Append($"dns={string.Concat(lan.Dns.Select(d => IPv4(d) + ";"))}\n");
        return text.Append("\n[ipv6]\nmethod=auto\n").ToString();
    }

    static string IPv4(string value) =>
        IPAddress.TryParse(value.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
            ? ip.ToString()
            : throw new ArgumentException($"Ungültige IPv4-Adresse '{value}'");

    /// <summary>Escaping of a string value in a key file.</summary>
    static string Escape(string value) => value.Replace("\\", "\\\\").Replace(" ", "\\s");

    /// <summary>Fields of a terse nmcli line, ":" and "\" are escaped with "\".</summary>
    internal static List<string> SplitTerse(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length)
                field.Append(line[++i]);
            else if (line[i] == ':')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
                field.Append(line[i]);
        }
        fields.Add(field.ToString());
        return fields;
    }

    public static object[] Interfaces() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(i => i.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(i => (object)new
        {
            name = i.Name,
            up = i.OperationalStatus == OperationalStatus.Up,
            addresses = i.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => $"{a.Address}/{a.PrefixLength}")
                .ToArray(),
        })
        .ToArray();

    public static async Task<WifiNetwork[]> ScanAsync(CancellationToken ct)
    {
        await TryRunAsync("rfkill", ["unblock", "wifi"], ct);
        var output = await NmcliAsync(["-t", "-f", "IN-USE,SSID,SIGNAL,SECURITY", "device", "wifi", "list", "--rescan", "yes"], ct);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(SplitTerse)
            .Where(f => f.Count == 4 && f[1].Length > 0)
            .Select(f => new WifiNetwork(f[1], int.TryParse(f[2], out var s) ? s : 0, f[3], f[0] == "*"))
            .GroupBy(n => n.Ssid)
            .Select(g => g.OrderByDescending(n => n.Active).ThenByDescending(n => n.Signal).First())
            .OrderByDescending(n => n.Signal)
            // Keep the answer small enough for Bluetooth.
            .Take(30)
            .ToArray();
    }

    [SupportedOSPlatform("linux")]
    public static async Task ApplyWifiAsync(WifiRequest wifi, CancellationToken ct)
    {
        var profile = WifiProfile(wifi);
        if (!string.IsNullOrEmpty(wifi.Country))
        {
            if (!CountryCode().IsMatch(wifi.Country))
                throw new ArgumentException("Ländercode im Format DE angeben");
            // Raspberry Pi OS keeps the radio blocked until a country is set.
            if (File.Exists("/usr/bin/raspi-config"))
                await TryRunAsync("raspi-config", ["nonint", "do_wifi_country", wifi.Country], ct);
            else
                await TryRunAsync("iw", ["reg", "set", wifi.Country], ct);
        }
        await TryRunAsync("rfkill", ["unblock", "wifi"], ct);
        await ActivateAsync(WifiName, profile, ct);
    }

    [SupportedOSPlatform("linux")]
    public static async Task ApplyLanAsync(LanRequest lan, CancellationToken ct)
    {
        var device = lan.Interface;
        if (string.IsNullOrEmpty(device))
        {
            var devices = await NmcliAsync(["-t", "-f", "DEVICE,TYPE", "device"], ct);
            device = devices.Split('\n').Select(SplitTerse).FirstOrDefault(f => f.Count == 2 && f[1] == "ethernet")?[0]
                ?? throw new InvalidOperationException("Kein LAN-Anschluss gefunden");
        }
        await ActivateAsync(LanName, LanProfile(lan, device), ct);
    }

    [SupportedOSPlatform("linux")]
    static async Task ActivateAsync(string name, string profile, CancellationToken ct)
    {
        if (!Directory.Exists(Folder))
            throw new InvalidOperationException("NetworkManager ist auf diesem Gerät nicht eingerichtet");
        var path = Path.Combine(Folder, name + ".nmconnection");
        // NetworkManager only reads files nobody else can access.
        File.Delete(path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        await using (var writer = new StreamWriter(path, new UTF8Encoding(false), options))
            await writer.WriteAsync(profile);
        await NmcliAsync(["connection", "load", path], ct);
        await NmcliAsync(["--wait", "30", "connection", "up", "id", name], ct);
    }

    static async Task<string> NmcliAsync(string[] args, CancellationToken ct)
    {
        var (code, output, error) = await RunAsync("nmcli", args, ct);
        return code == 0 ? output : throw new IOException($"nmcli: {error.Trim()} (Exit {code})");
    }

    /// <summary>For helpers which may be missing on a distribution.</summary>
    internal static async Task TryRunAsync(string file, string[] args, CancellationToken ct)
    {
        try
        {
            await RunAsync(file, args, ct);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception)
        {
        }
    }

    static async Task<(int Code, string Output, string Error)> RunAsync(string file, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["LC_ALL"] = "C.UTF-8";
        using var process = Process.Start(start) ?? throw new IOException($"{file} konnte nicht gestartet werden");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,15}$")]
    private static partial Regex InterfaceName();

    [GeneratedRegex("^[A-Z]{2}$")]
    private static partial Regex CountryCode();
}
