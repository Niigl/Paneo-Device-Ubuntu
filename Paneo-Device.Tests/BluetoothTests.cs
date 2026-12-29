using System.Text;
using Paneo.Device.Core.Bluetooth;

namespace Paneo.Device.Tests;

public class BluetoothTests
{
    [Fact]
    public void Base32MatchesRfc4648() => Assert.Equal("MZXW6YTBOI", BleProtocol.Base32("foobar"u8.ToArray()));

    [Fact]
    public void PacketsAreAssembledAgain()
    {
        var message = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        var assembler = new BleAssembler();
        var results = BleProtocol.Split(message, 100).Select(assembler.Add).ToList();
        Assert.All(results.SkipLast(1), Assert.Null);
        Assert.Equal(message, results[^1]);
    }

    [Fact]
    public void OnlyTheSetupCodeOpensMessagesAndOnlyOnce()
    {
        var secret = new byte[16];
        using var device = new BleSession(secret, new byte[16], new byte[16]);
        using var app = new BleSession(secret, new byte[16], new byte[16]);
        // What the device sends is not accepted as a message of the app (other key).
        var echo = device.Seal(BleProtocol.Json, "hi"u8);
        Assert.Null(app.Open(echo));

        using var other = new BleSession(Encoding.ASCII.GetBytes("0123456789abcdef"), new byte[16], new byte[16]);
        Assert.Null(device.Open(other.Seal(BleProtocol.Json, "x"u8)));
    }

    static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WindowIsOpenWhileNotSetUpOrPending()
    {
        var later = Start.AddDays(3);
        Assert.True(new SetupWindow(Start).IsOpen(later, configured: false, pending: false, connected: false));
        Assert.True(new SetupWindow(Start).IsOpen(later, configured: true, pending: true, connected: false));
    }

    [Fact]
    public void OfflineDeviceIsOpenOnlyAfterAStart()
    {
        var window = new SetupWindow(Start);
        Assert.False(window.IsOpen(Start.AddSeconds(5), true, false, false));
        Assert.True(window.IsOpen(Start.AddMinutes(1), true, false, false));
        Assert.False(window.IsOpen(Start.AddMinutes(11), true, false, false));
    }

    [Fact]
    public void ConnectedDeviceClosesAfterTheSetup()
    {
        var window = new SetupWindow(Start);
        Assert.False(window.IsOpen(Start.AddMinutes(1), true, false, true));
        window.Activity(Start.AddMinutes(1));
        Assert.True(window.IsOpen(Start.AddMinutes(2), true, false, true));
        Assert.False(window.IsOpen(Start.AddMinutes(4), true, false, true));
        // Losing the connection much later does not open it again.
        Assert.False(window.IsOpen(Start.AddHours(5), true, false, false));
        Assert.False(window.IsOpen(Start.AddHours(6), true, false, false));
    }

    [Fact]
    public void WifiProfileEncodesNameAndPassword()
    {
        var profile = NetworkManager.WifiProfile(new WifiRequest("Büro;1", @"pa ss\word"));
        Assert.Contains("ssid=66;195;188;114;111;59;49;\n", profile);
        Assert.Contains("psk=pa\\sss\\\\word\n", profile);
        Assert.Contains("key-mgmt=wpa-psk", profile);
        Assert.DoesNotContain("wifi-security", NetworkManager.WifiProfile(new WifiRequest("open", null)));
    }

    [Theory]
    [InlineData("", "password123")]
    [InlineData("ok", "short")]
    [InlineData("ok", "password\n[ipv4]")]
    public void WrongWifiValuesAreRejected(string ssid, string password) =>
        Assert.Throws<ArgumentException>(() => NetworkManager.WifiProfile(new WifiRequest(ssid, password)));

    [Fact]
    public void LanProfiles()
    {
        var profile = NetworkManager.LanProfile(new LanRequest("static", "192.168.1.20/24", "192.168.1.1", ["1.1.1.1"]), "eth0");
        Assert.Contains("address1=192.168.1.20/24,192.168.1.1\n", profile);
        Assert.Contains("dns=1.1.1.1;\n", profile);
        Assert.Contains("method=auto", NetworkManager.LanProfile(new LanRequest("dhcp"), "eth0"));
        Assert.Throws<ArgumentException>(() => NetworkManager.LanProfile(new LanRequest("static", "192.168.1.20"), "eth0"));
        Assert.Throws<ArgumentException>(() => NetworkManager.LanProfile(new LanRequest("dhcp"), "eth0\nx"));
    }

    [Fact]
    public void NmcliFieldsAreUnescaped() =>
        Assert.Equal(["*", "a:b", "70", "WPA2"], NetworkManager.SplitTerse(@"*:a\:b:70:WPA2"));

    [Fact]
    public void ProvisionedSettingsAreSavedAndOverrideTheFile()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Config Load(FileConfig? overrides) => Config.Merge(
                Core.Cli.Parse([], _ => null),
                Provisioning.Overlay(new FileConfig { Bluetooth = true, DeviceStateDir = dir }, overrides ?? Provisioning.Read(dir)),
                null);
            var holder = new ConfigHolder(Load(null), o => Load(o?.File));
            var changed = holder.Changed;

            Assert.Throws<ConfigException>(() => holder.Apply(new ProvisionRequest("worker:7098", "https://w:7052")));
            Assert.Throws<ArgumentException>(() => holder.Apply(new ProvisionRequest(CaPem: "no certificate")));
            Assert.False(File.Exists(Path.Combine(dir, Provisioning.FileName)));
            Assert.False(changed.IsCompleted);

            holder.Apply(new ProvisionRequest("https://w:7098", "https://w:7052", DeviceName: "Foyer: \"A\"", Reregister: true));
            Assert.True(changed.IsCompleted);
            Assert.True(holder.Current.IsComplete);
            Assert.Equal("Foyer: \"A\"", holder.Current.DeviceName);
            Assert.True(holder.TakeReregister());
            Assert.False(holder.TakeReregister());

            // An empty string removes the override, null keeps it.
            holder.Apply(new ProvisionRequest(DeviceName: ""));
            Assert.Null(holder.Current.DeviceNameOverride);
            Assert.Equal("https://w:7098", holder.Current.WorkerUrl);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
