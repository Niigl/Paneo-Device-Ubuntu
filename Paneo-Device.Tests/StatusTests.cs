namespace Paneo.Device.Tests;

public class StatusTests
{
    [Fact]
    public void ParsesProcStatCpuLine()
    {
        var (busy, total) = StatusCollector.ParseCpuLine("cpu  100 0 50 800 50 0 0 0 0 0")!.Value;
        Assert.Equal(1000UL, total);
        Assert.Equal(150UL, busy);
    }
}
