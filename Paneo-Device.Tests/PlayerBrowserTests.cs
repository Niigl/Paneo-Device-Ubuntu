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
