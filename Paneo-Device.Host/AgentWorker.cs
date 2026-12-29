using Paneo.Device.Core;

namespace Paneo.Device.Host;

/// <summary>Runs the device agent (registration, mTLS connection, status) next to the web server.</summary>
internal sealed class AgentWorker(ConfigHolder config, ContentStore content, AgentStatus status, ILoggerFactory loggerFactory, IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting (Kestrel) before the synchronous setup of the agent runs.
        await Task.Yield();

        var log = loggerFactory.CreateLogger("paneo_device");
        Config? previous = null;
        var waiting = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = config.Changed;
            var cfg = config.Current;
            if (!cfg.IsComplete)
            {
                if (!waiting)
                    log.LogInformation("not configured yet, waiting for the setup over bluetooth");
                waiting = true;
                await Task.WhenAny(changed, Task.Delay(Timeout.Infinite, stoppingToken));
                continue;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            using var done = new CancellationTokenSource();
            var watch = StopOnChangeAsync(changed, stop, done.Token);
            try
            {
                // Certificates of another worker are worthless, register there.
                if (config.TakeReregister() || (previous is not null && previous.WorkerUrl != cfg.WorkerUrl))
                {
                    var store = Store.Open(cfg.StateDir);
                    store.ClearCredentials();
                    store.ClearRegistration();
                    content.Clear();
                }
                previous = cfg;
                await DeviceAgent.RunAsync(cfg, content, status, log, stop.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                log.LogInformation("shutting down");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                log.LogInformation("configuration changed, restarting the agent");
            }
            catch (Exception e)
            {
                log.LogError("{Error}", Errors.Describe(e));
                // With Bluetooth the app can correct a wrong setting, so keep running.
                if (!cfg.BluetoothActive)
                {
                    Environment.ExitCode = 1;
                    lifetime.StopApplication();
                    return;
                }
                await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(30), stoppingToken));
            }
            finally
            {
                status.Pending = null;
                status.Connected = false;
                await done.CancelAsync();
                await watch;
            }
        }
    }

    static async Task StopOnChangeAsync(Task changed, CancellationTokenSource stop, CancellationToken done)
    {
        await Task.WhenAny(changed, Task.Delay(Timeout.Infinite, done));
        if (changed.IsCompleted)
            await stop.CancelAsync();
    }
}
