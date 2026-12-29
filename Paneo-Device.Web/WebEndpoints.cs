using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;
using Paneo.Device.Core;
using QRCoder;

namespace Paneo.Device.Web;

/// <summary>Response of <c>GET /api/info</c>.</summary>
public sealed record AgentInfo(string Version, string DeviceName, string WorkerUrl, string GrpcEndpoint, string? ConfigFile);

public static class WebEndpoints
{
    /// <summary>Serves the embedded frontend and the local API. Needs <see cref="ConfigHolder"/>, <see cref="ContentStore"/> and <see cref="AgentStatus"/> as services.</summary>
    public static WebApplication MapPaneoWeb(this WebApplication app)
    {
        var files = new ManifestEmbeddedFileProvider(typeof(WebEndpoints).Assembly, "wwwroot");
        // The device's page is the player.
        app.Use((context, next) =>
        {
            if (context.Request.Path != "/")
                return next(context);
            context.Response.Redirect("/player");
            return Task.CompletedTask;
        });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
            .WithName("Health");

        var api = app.MapGroup("/api");
        MapPlayer(api);
        api.MapGet("/info", (ConfigHolder config) =>
            {
                var c = config.Current;
                return new AgentInfo(DeviceAgent.Version, c.DeviceName, c.WorkerUrl, c.GrpcEndpoint, c.ConfigFile);
            })
            .WithName("GetAgentInfo");
        // Unknown API paths are a 404, not the web page.
        api.MapFallback(() => Results.NotFound());

        // Client side routes of the frontend.
        app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
        return app;
    }

    static string QrCode(SetupInfo setup)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode($"paneo://setup?v=1&n={setup.Name}&k={setup.Code}", QRCodeGenerator.ECCLevel.M);
        var svg = new SvgQRCode(data).GetGraphic(8);
        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }

    /// <summary>What the player page (/player) shows, and the downloaded files.</summary>
    static void MapPlayer(RouteGroupBuilder api)
    {
        api.MapGet("/player", (ContentStore content, AgentStatus status, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var state = Playback.At(content.Plan, DateTimeOffset.UtcNow);
            // A device that still has to be approved shows its fingerprint instead of content.
            if (status.Pending is { } pending)
                state = state with { Zones = [], Registration = pending };
            // The code gives control over the device: only for the browser on the device itself.
            return status.Setup is { } setup && context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
                ? state with { Setup = new SetupScreen(setup.Name, setup.Code, QrCode(setup)) }
                : state;
        }).WithName("GetPlayerState");

        api.MapGet("/files/{name}", (string name, ContentStore content, HttpResponse response) =>
        {
            // Only files of the active plan, so the name can never leave the content folder.
            var file = content.Plan.Files.FirstOrDefault(f => ContentStore.FileName(f) == name);
            if (file is null || !content.Has(file)
                || !Playback.ContentTypes.TryGetValue(Path.GetExtension(name), out var type))
                return Results.NotFound();

            // Uploaded content: never interpreted as anything else than the media it claims to be.
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            var stream = new FileStream(content.PathOf(file), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return Results.File(stream, type, enableRangeProcessing: true);
        }).WithName("GetContentFile");
    }
}
