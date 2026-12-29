namespace Paneo.Device.Tests;

public class ResetTests
{
    static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SwitchMustBeHeldAndTriggersOnce()
    {
        var detector = new HoldDetector(TimeSpan.FromSeconds(5));
        bool At(bool pressed, int second) => detector.Update(pressed, Start.AddSeconds(second));

        // Closed since the start: ignored until it was open once.
        Assert.False(At(true, 0));
        Assert.False(At(true, 60));
        Assert.False(At(false, 61));
        Assert.False(At(true, 62));
        Assert.False(At(false, 65));
        Assert.False(At(true, 66));
        Assert.False(At(true, 70));
        Assert.True(At(true, 71));
        Assert.False(At(true, 90));
    }

    [Fact]
    public async Task ResetRemovesStateAndWorkerButKeepsOtherSettings()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var config = Path.Combine(dir, "config.yml");
            File.WriteAllText(config,
                "worker:\n  url: https://w:1\n  grpc_endpoint: https://w:2\ndevice:\n  name: foyer\nbluetooth:\n  enabled: true\ngpio:\n  reset_pin: 17\n");
            foreach (var name in new[] { "device.key", "device.crt", "provisioned.yml", "unrelated.txt" })
                File.WriteAllText(Path.Combine(dir, name), "x");

            var cfg = Config.Merge(Core.Cli.Parse([], _ => null), Config.ParseFile(File.ReadAllText(config)), config) with { StateDir = dir };
            await FactoryReset.RunAsync(cfg, _ => { });

            Assert.False(File.Exists(Path.Combine(dir, "device.key")));
            Assert.False(File.Exists(Path.Combine(dir, "device.crt")));
            Assert.False(File.Exists(Path.Combine(dir, "provisioned.yml")));
            Assert.True(File.Exists(Path.Combine(dir, "unrelated.txt")));
            Assert.True(File.Exists(config + ".bak"));
            var file = Config.ParseFile(File.ReadAllText(config));
            Assert.Null(file.WorkerUrl);
            Assert.Null(file.DeviceName);
            Assert.True(file.Bluetooth);
            Assert.Equal(17UL, file.GpioResetPin);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PinIsChecked() =>
        Assert.Throws<ConfigException>(() => Config.Merge(Core.Cli.Parse([], _ => null),
            Config.ParseFile("worker:\n  url: https://w:1\n  grpc_endpoint: https://w:2\ngpio:\n  reset_pin: 99\n"), null));
}
