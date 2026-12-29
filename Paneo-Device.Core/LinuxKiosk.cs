// The systemd service runs as root without a screen. It starts the player in the desktop session
// of the logged in user, as a unit of that user (needed by snap, and never a browser as root).

using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace Paneo.Device.Core;

internal sealed record DesktopSession(uint Uid, string User, string Type, string Display, bool Active);

public static class LinuxKiosk
{
    const string Unit = "paneo-player.service";
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>Keeps the player open until cancelled: after a login, and again if the browser is closed.</summary>
    [SupportedOSPlatform("linux")]
    public static async Task RunAsync(Config cfg, ILogger log, CancellationToken ct)
    {
        var url = PlayerBrowser.PlayerUrl(cfg.HttpListen);
        DesktopSession? shown = null;
        string? lastProblem = null;
        try
        {
            while (true)
            {
                string? problem = null;
                try
                {
                    var session = await FindSessionAsync(ct);
                    if (session is null)
                        problem = "waiting for a desktop session (enable the automatic login of a user)";
                    else if ((await UserAsync(session, ["systemctl"], ["is-active", "--quiet", Unit], ct)).Code != 0)
                    {
                        await StartAsync(session, url, ct);
                        log.LogInformation("player opened for user {User} at {Url}", session.User, url);
                        shown = session;
                    }
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    problem = Errors.Describe(e);
                }
                if (problem is not null && problem != lastProblem)
                    log.LogWarning("player not opened: {Problem}", problem);
                lastProblem = problem;
                await Task.Delay(Interval, ct);
            }
        }
        finally
        {
            // The window closes with the agent.
            if (shown is not null)
            {
                try { await UserAsync(shown, ["systemctl"], ["stop", Unit], CancellationToken.None); }
                catch (Exception e) { log.LogDebug("cannot close the player: {Error}", Errors.Describe(e)); }
            }
        }
    }

    static async Task<DesktopSession?> FindSessionAsync(CancellationToken ct)
    {
        var list = await CommandAsync("loginctl", ["list-sessions", "--no-legend"], ct);
        var found = new List<DesktopSession>();
        foreach (var line in list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var id = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            var show = await CommandAsync("loginctl",
                ["show-session", id, "-p", "User", "-p", "Name", "-p", "Type", "-p", "Class", "-p", "Remote", "-p", "State", "-p", "Display"], ct);
            if (ParseSession(show.Output) is { } session)
                found.Add(session);
        }
        return found.OrderByDescending(s => s.Active).FirstOrDefault();
    }

    /// <summary>Null unless it is the local desktop of a normal user (no greeter, console, SSH or root).</summary>
    internal static DesktopSession? ParseSession(string properties)
    {
        var values = properties.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().Split('=', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0], p => p[1]);
        string Get(string key) => values.GetValueOrDefault(key, "");

        return Get("Type") is "x11" or "wayland" && Get("Class") == "user" && Get("Remote") == "no"
            && Get("State") is "active" or "online" && uint.TryParse(Get("User"), out var uid) && uid != 0
            ? new DesktopSession(uid, Get("Name"), Get("Type"), Get("Display"), Get("State") == "active")
            : null;
    }

    [SupportedOSPlatform("linux")]
    static async Task StartAsync(DesktopSession session, string url, CancellationToken ct)
    {
        var browser = PlayerBrowser.Candidates().FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("Chromium is not installed (apt install chromium)");
        // Ubuntu: chromium-browser only forwards to the snap.
        var snap = File.Exists("/snap/bin/chromium") && browser is "/snap/bin/chromium" or "/usr/bin/chromium-browser";
        if (snap)
            browser = "/snap/bin/chromium";

        var home = (await CommandAsync("getent", ["passwd", session.User], ct)).Output.Trim().Split(':') is { Length: >= 6 } entry
            ? entry[5]
            : throw new InvalidOperationException($"no home directory of user {session.User}");
        // A snap may not write into hidden folders of the home directory.
        var profile = Path.Combine(home, snap ? "snap/chromium/common/paneo-player" : ".config/paneo-player");

        var environment = new List<string>();
        var runtime = $"/run/user/{session.Uid}";
        var wayland = Directory.Exists(runtime)
            ? Directory.EnumerateFileSystemEntries(runtime, "wayland-*").Select(Path.GetFileName)
                .Where(n => !n!.EndsWith(".lock", StringComparison.Ordinal)).Order().FirstOrDefault()
            : null;
        if (session.Type == "wayland" && wayland is not null)
            environment.Add($"--setenv=WAYLAND_DISPLAY={wayland}");
        else
        {
            environment.Add($"--setenv=DISPLAY={(session.Display.Length > 0 ? session.Display : ":0")}");
            var authority = new[] { $"{runtime}/gdm/Xauthority", $"{home}/.Xauthority" }.FirstOrDefault(File.Exists);
            if (authority is not null)
                environment.Add($"--setenv=XAUTHORITY={authority}");
        }

        // A failed unit of an earlier start would block the name.
        await UserAsync(session, ["systemctl"], ["reset-failed", Unit], ct);
        var result = await UserAsync(session, ["systemd-run"],
            [$"--unit={Unit}", "--collect", "--quiet", .. environment, browser, .. PlayerBrowser.KioskArguments(profile, url)], ct);
        if (result.Code != 0)
            throw new IOException($"systemd-run: {result.Error.Trim()}");
    }

    static Task<(int Code, string Output, string Error)> UserAsync(DesktopSession session, string[] command, string[] args, CancellationToken ct) =>
        CommandAsync(command[0], ["--user", $"--machine={session.User}@.host", .. args], ct);

    static async Task<(int Code, string Output, string Error)> CommandAsync(string file, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start) ?? throw new IOException($"cannot start {file}");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }
}
