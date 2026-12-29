using System.Text.RegularExpressions;

namespace Paneo.Device.Tests;

public class ConfigTests
{
    static Cli Cli(params string[] args) => Core.Cli.Parse(args, _ => null);

    [Fact]
    public void ExampleConfigWaitsForSetupOverBluetooth()
    {
        // The shipped example is valid YAML for this layout, the worker is set by hand or by the app.
        var file = Config.ParseFile(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "example-config.yml")));
        var cfg = Config.Merge(Cli(), file, null);
        Assert.True(cfg.Bluetooth);
        Assert.False(cfg.IsComplete);
    }

    [Theory]
    [InlineData("example-config.yml")]
    [InlineData("windows-config.yml")]
    public void TemplatesListEverySetting(string name)
    {
        // With every "# key: value" line active, each setting of the file has a value.
        var text = Regex.Replace(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, name)),
            @"^( *)# ([a-z_]+: )", "$1$2", RegexOptions.Multiline);
        var file = Config.ParseFile(text);
        Assert.All(typeof(FileConfig).GetProperties(), p => Assert.True(p.GetValue(file) is not null, p.Name));
    }

    [Fact]
    public void FileValuesAreUsed()
    {
        var file = Config.ParseFile(
            "worker:\n  url: https://w:7098/\n  grpc_endpoint: https://w:7052\ndevice:\n  name: foyer\nintervals:\n  status_seconds: 60\n");
        var cfg = Config.Merge(Cli(), file, null);
        Assert.Equal("https://w:7098", cfg.WorkerUrl);
        Assert.Equal("foyer", cfg.DeviceName);
        Assert.Equal(60UL, cfg.StatusIntervalSecs);
        Assert.Equal(5UL, cfg.PollIntervalSecs);
        Assert.Equal(Config.DefaultStateDir(), cfg.StateDir);
    }

    [Fact]
    public void CommandLineOverridesFile()
    {
        var file = Config.ParseFile("worker:\n  url: https://file:7098\n  grpc_endpoint: https://file:7052\n");
        var cfg = Config.Merge(Cli("--worker-url", "https://cli:7098"), file, null);
        Assert.Equal("https://cli:7098", cfg.WorkerUrlRaw);
        Assert.Equal("https://file:7052", cfg.GrpcEndpoint);
    }

    [Fact]
    public void EnvironmentIsOverriddenByCommandLine()
    {
        var env = new Dictionary<string, string> { ["PANEO_WORKER_URL"] = "https://env:1", ["PANEO_STATUS_INTERVAL"] = "7" };
        var cli = Core.Cli.Parse(["--worker-url=https://cli:2", "--grpc-endpoint", "https://g:3"], k => env.GetValueOrDefault(k));
        var cfg = Config.Merge(cli, new FileConfig(), null);
        Assert.Equal("https://cli:2", cfg.WorkerUrlRaw);
        Assert.Equal(7UL, cfg.StatusIntervalSecs);
    }

    [Fact]
    public void HttpListenDefaultsToLocalhostAndCanBeSet()
    {
        const string worker = "worker:\n  url: https://w:1\n  grpc_endpoint: https://w:2\n";
        Assert.Equal(Config.DefaultHttpListen, Config.Merge(Cli(), Config.ParseFile(worker), null).HttpListen);

        var file = Config.ParseFile(worker + "http:\n  listen: http://0.0.0.0:6000\n");
        Assert.Equal("http://0.0.0.0:6000", Config.Merge(Cli(), file, null).HttpListen);
        Assert.Equal("http://127.0.0.1:7000", Config.Merge(Cli("--http-listen", "http://127.0.0.1:7000"), file, null).HttpListen);
        Assert.Throws<ConfigException>(() => Config.Merge(Cli("--http-listen", "localhost:7000"), file, null));
    }

    [Fact]
    public void MissingWorkerUrlIsAnError()
    {
        var err = Assert.Throws<ConfigException>(() => Config.Merge(Cli(), new FileConfig(), null));
        Assert.Contains("worker.url", err.Message);
    }

    [Fact]
    public void UnknownKeysAreRejected() =>
        Assert.Throws<ConfigException>(() => Config.ParseFile("worker:\n  urll: https://typo\n"));

    [Fact]
    public void EmptyFileIsFine() => Config.ParseFile("# nothing yet\n\n");

    [Fact]
    public void ResolveIsParsed()
    {
        var file = Config.ParseFile("worker:\n  url: https://localhost:7098\n  grpc_endpoint: https://x:7052\n  resolve: localhost=172.20.224.1\n");
        var cfg = Config.Merge(Cli(), file, null);
        Assert.Equal("localhost", cfg.WorkerResolve!.Value.Host);
        Assert.Equal("172.20.224.1", cfg.WorkerResolve!.Value.Ip.ToString());
    }

    [Fact]
    public void UnknownArgumentIsAnError() => Assert.Throws<ConfigException>(() => Cli("--nope"));
}
