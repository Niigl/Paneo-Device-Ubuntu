using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;
using Paneo.Device.Core;

namespace Paneo.Device.Web;

/// <summary>Response of <c>GET /api/info</c>.</summary>
public sealed record AgentInfo(string Version, string DeviceName, string WorkerUrl, string GrpcEndpoint, string? ConfigFile);

public static class WebEndpoints
{
    /// <summary>Serves the embedded frontend and the local API. Needs <see cref="Config"/> as a service.</summary>
    public static WebApplication MapPaneoWeb(this WebApplication app)
    {
        var files = new ManifestEmbeddedFileProvider(typeof(WebEndpoints).Assembly, "wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
            .WithName("Health");

        var api = app.MapGroup("/api");
        api.MapGet("/info", (Config c) => new AgentInfo(DeviceAgent.Version, c.DeviceName, c.WorkerUrl, c.GrpcEndpoint, c.ConfigFile))
            .WithName("GetAgentInfo");
        // Unknown API paths are a 404, not the web page.
        api.MapFallback(() => Results.NotFound());

        // Client side routes of the frontend.
        app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
        return app;
    }
}
