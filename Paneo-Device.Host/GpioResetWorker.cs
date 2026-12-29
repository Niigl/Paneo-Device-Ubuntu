using Paneo.Device.Core;

namespace Paneo.Device.Host;

/// <summary>Set by the switch, Program.cs resets the device after everything stopped.</summary>
internal sealed class ResetRequest
{
    public bool Requested { get; set; }
}

/// <summary>Watches the reset switch (gpio.reset_pin), Linux only.</summary>
internal sealed class GpioResetWorker(ConfigHolder config, ResetRequest reset, ILoggerFactory loggerFactory, IHostApplicationLifetime lifetime)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = config.Current;
        if (cfg.GpioResetPin is not { } pin || !OperatingSystem.IsLinux())
            return;
        await Task.Yield();

        var log = loggerFactory.CreateLogger("paneo_gpio");
        try
        {
            using var input = GpioInput.Open(pin);
            var detector = new HoldDetector(TimeSpan.FromSeconds(cfg.GpioHoldSeconds));
            log.LogInformation("reset switch on GPIO{Pin}: close it to GND for {Seconds}s to reset the device", pin, cfg.GpioHoldSeconds);
            while (!detector.Update(input.Pressed, DateTimeOffset.UtcNow))
                await Task.Delay(100, stoppingToken);

            log.LogWarning("reset switch held, resetting the device");
            reset.Requested = true;
            lifetime.StopApplication();
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            // The device works without the switch.
            log.LogError("reset switch not available: {Error}", Errors.Describe(e));
        }
    }
}
