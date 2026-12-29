namespace Paneo.Device.Tests;

public class PlayerBrowserTests
{
    [Theory]
    [InlineData("http://localhost:5080", "http://localhost:5080/player")]
    [InlineData("http://0.0.0.0:5080/", "http://localhost:5080/player")]
    [InlineData("http://*:80;https://*:443", "http://localhost:80/player")]
    public void PlayerUrlIsReachableLocally(string listen, string expected) =>
        Assert.Equal(expected, PlayerBrowser.PlayerUrl(listen));

    [Fact]
    public void TheBrowserMayPlaySoundWithoutAClick()
    {
        var cfg = new Config { WorkerUrlRaw = "https://w", GrpcEndpoint = "https://w", StateDir = "state" };
        Assert.Contains("--autoplay-policy=no-user-gesture-required", PlayerBrowser.Arguments(cfg));
    }
}

public class LinuxKioskTests
{
    static string Session(string type = "wayland", string cls = "user", string remote = "no", string user = "1000") =>
        $"User={user}\nName=pi\nType={type}\nClass={cls}\nRemote={remote}\nState=active\nDisplay=\n";

    [Fact]
    public void OnlyTheLocalDesktopOfAUserGetsThePlayer()
    {
        Assert.Equal("pi", LinuxKiosk.ParseSession(Session())!.User);
        Assert.NotNull(LinuxKiosk.ParseSession(Session("x11")));
        Assert.Null(LinuxKiosk.ParseSession(Session("tty")));
        Assert.Null(LinuxKiosk.ParseSession(Session(cls: "greeter")));
        Assert.Null(LinuxKiosk.ParseSession(Session(remote: "yes")));
        Assert.Null(LinuxKiosk.ParseSession(Session(user: "0")));
    }
}
