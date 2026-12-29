using Paneo.Device.Core;
using Paneo.Device.Core.Bluetooth;

namespace Paneo.Device.Host;

/// <summary>Setup by the app over Bluetooth LE, if enabled.</summary>
internal sealed class BluetoothWorker(ConfigHolder config, AgentStatus status, ILoggerFactory loggerFactory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.Current.BluetoothActive || !OperatingSystem.IsLinux())
            return;
        await Task.Yield();
        await new BleSetupService(config, status, loggerFactory.CreateLogger("paneo_bluetooth")).RunAsync(stoppingToken);
    }
}
