using Paneo.Device.Core;

namespace Paneo.Device.Host;

/// <summary>player.open_browser for the Linux service (root): the kiosk in the user's desktop.</summary>
internal sealed class KioskWorker(ConfigHolder config, ILoggerFactory loggerFactory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = config.Current;
        if (!cfg.OpenPlayer || !OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess)
            return;
        await Task.Yield();
        await LinuxKiosk.RunAsync(cfg, loggerFactory.CreateLogger("paneo_player"), stoppingToken);
    }
}
