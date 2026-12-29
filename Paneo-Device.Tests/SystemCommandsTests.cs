using Paneo.Device.Core;

namespace Paneo.Device.Tests;

public class SystemCommandsTests
{
    [Theory]
    [InlineData("paneo-device")]
    [InlineData("NetworkManager")]
    public void ServicesTheConnectionNeedsCanOnlyBeRestarted(string service) =>
        Assert.Equal(["restart"], SystemCommands.AllowedActions(service));

    [Fact]
    public void ReadsTheAptList()
    {
        var packages = SystemCommands.ParseApt(
            "Listing... Done\nlibc6/stable-security 2.36-9+deb12u15 amd64 [upgradable from: 2.36-9+deb12u14]\n");

        var p = Assert.Single(packages);
        Assert.Equal(("libc6", "2.36-9+deb12u14", "2.36-9+deb12u15"), (p.Name, p.Current, p.Available));
    }

    [Fact]
    public void ReadsDnfCheckUpdateWithoutObsoletes()
    {
        var packages = SystemCommands.ParseDnf(
            "Last metadata expiration check: 0:10:00 ago on Mon 28 Dec 2026.\n\n" +
            "kernel.x86_64          6.12.4-200.fc41        updates\n" +
            "openssl-libs.x86_64    1:3.2.2-10.fc41        updates\n" +
            "Obsoleting Packages\n" +
            "old.noarch             1.0-1.fc41             updates\n");

        Assert.Equal(["kernel.x86_64", "openssl-libs.x86_64"], packages.Select(p => p.Name));
        Assert.Equal("1:3.2.2-10.fc41", packages[1].Available);
    }
}
