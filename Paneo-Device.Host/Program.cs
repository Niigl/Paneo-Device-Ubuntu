using Microsoft.Extensions.Logging.Console;
using Paneo.Device.Core;
using Paneo.Device.Host;
using Paneo.Device.Web;

// The Paneo configuration (YAML file, PANEO_* variables, command line) is the only source of
// settings, so the arguments are not passed to ASP.NET Core (Config.Load rejects unknown ones).
Config cfg;
LogLevel level;
try
{
    cfg = Config.Load(args);
    level = Config.ParseLogLevel(cfg.LogLevel);
}
catch (CliExitException e)
{
    Console.Out.Write(e.Output.EndsWith('\n') ? e.Output : e.Output + "\n");
    return 0;
}
catch (ConfigException e)
{
    Console.Error.WriteLine($"paneo-device: configuration error: {e.Message}");
    return DeviceAgent.ExitConfig;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    // Under systemd the working directory is "/".
    ContentRootPath = AppContext.BaseDirectory,
});
builder.WebHost.UseUrls(cfg.HttpListen.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
ConfigureLogging(builder.Logging, level);

builder.Services.AddSingleton(cfg);
// Shared by the agent (downloads) and the player page.
builder.Services.AddSingleton(new ContentStore(cfg.StateDir));
builder.Services.AddSingleton<AgentStatus>();
builder.Services.AddHostedService<AgentWorker>();
builder.Services.AddControllers();
builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Environment.IsDevelopment())
    app.MapOpenApi();

app.MapControllers();
app.MapPaneoWeb();

if (cfg.OpenPlayer)
{
    // Once the web server listens. The window closes with the agent.
    System.Diagnostics.Process? browser = null;
    app.Lifetime.ApplicationStarted.Register(() => browser = PlayerBrowser.Open(cfg, app.Logger));
    app.Lifetime.ApplicationStopping.Register(() =>
    {
        if (browser is { HasExited: false })
            browser.Kill(entireProcessTree: true);
    });
}

await app.RunAsync();
// AgentWorker sets a non-zero exit code when the agent stops with an error.
return Environment.ExitCode;

static void ConfigureLogging(ILoggingBuilder logging, LogLevel level)
{
    logging.ClearProviders();
    logging.SetMinimumLevel(level);
    // Keep the noisy framework categories quiet unless explicitly debugging.
    var frameworkLevel = level <= LogLevel.Debug ? level : LogLevel.Warning;
    logging.AddFilter("System", frameworkLevel);
    logging.AddFilter("Microsoft", frameworkLevel);
    logging.AddFilter("Grpc", frameworkLevel);
    // Startup message with the listen addresses stays visible.
    logging.AddFilter("Microsoft.Hosting.Lifetime", level);

    // Under systemd the journal adds timestamps itself and understands <N> priority prefixes.
    var underSystemd = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JOURNAL_STREAM"));
    if (underSystemd)
    {
        logging.AddSystemdConsole(o =>
        {
            o.IncludeScopes = false;
            o.UseUtcTimestamp = true;
        });
    }
    else
    {
        logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.IncludeScopes = false;
            o.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z' ";
            o.UseUtcTimestamp = true;
            o.ColorBehavior = LoggerColorBehavior.Default;
        });
    }
}
