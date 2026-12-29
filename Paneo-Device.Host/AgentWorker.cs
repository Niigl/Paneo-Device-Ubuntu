using Paneo.Device.Core;

namespace Paneo.Device.Host;

/// <summary>Runs the device agent (registration, mTLS connection, status) next to the web server.</summary>
internal sealed class AgentWorker(Config cfg, ContentStore content, AgentStatus status, ILoggerFactory loggerFactory, IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting (Kestrel) before the synchronous setup of the agent runs.
        await Task.Yield();

        var log = loggerFactory.CreateLogger("paneo_device");
        try
        {
            await DeviceAgent.RunAsync(cfg, content, status, log, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            log.LogInformation("shutting down");
        }
        catch (Exception e)
        {
            log.LogError("{Error}", Errors.Describe(e));
            Environment.ExitCode = 1;
            lifetime.StopApplication();
        }
    }
}
