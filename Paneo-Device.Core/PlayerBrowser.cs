// Opens the player page in a full screen browser. Browsers only play sound without a click if
// they are started with --autoplay-policy=no-user-gesture-required, so the agent starts it itself.

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Paneo.Device.Core;

public static class PlayerBrowser
{
    /// <summary>Starts the browser; null (with a warning) if none is installed or it cannot be started.</summary>
    public static Process? Open(Config cfg, ILogger log)
    {
        var browser = Candidates().FirstOrDefault(File.Exists);
        if (browser is null)
        {
            log.LogWarning("no Edge, Chrome or Chromium found, open {Url} yourself", PlayerUrl(cfg.HttpListen));
            return null;
        }

        var start = new ProcessStartInfo(browser);
        foreach (var argument in Arguments(cfg))
            start.ArgumentList.Add(argument);
        try
        {
            log.LogInformation("opening the player in {Browser}", browser);
            return Process.Start(start);
        }
        catch (Exception e)
        {
            log.LogWarning("cannot start {Browser}: {Error}", browser, Errors.Describe(e));
            return null;
        }
    }

    internal static IReadOnlyList<string> Arguments(Config cfg) =>
        KioskArguments(Path.GetFullPath(Path.Combine(cfg.StateDir, "browser")), PlayerUrl(cfg.HttpListen));

    internal static IReadOnlyList<string> KioskArguments(string profile, string url) =>
    [
        // Own profile: a browser the user already has open would ignore the options.
        "--user-data-dir=" + profile,
        "--autoplay-policy=no-user-gesture-required",
        "--no-first-run",
        "--no-default-browser-check",
        "--noerrdialogs",
        // No question for the keyring after an automatic login, no "restore pages" after a power cut.
        "--password-store=basic",
        "--disable-session-crashed-bubble",
        "--ozone-platform-hint=auto",
        "--edge-kiosk-type=fullscreen",
        "--kiosk",
        url,
    ];

    /// <summary>The first listen address, reachable from this machine.</summary>
    internal static string PlayerUrl(string listen)
    {
        var first = listen.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        foreach (var any in new[] { "//0.0.0.0", "//*", "//+", "//[::]" })
            first = first.Replace(any, "//localhost");
        return first.TrimEnd('/') + "/player";
    }

    internal static IEnumerable<string> Candidates()
    {
        if (!OperatingSystem.IsWindows())
            return ["/usr/bin/chromium", "/usr/bin/chromium-browser", "/snap/bin/chromium", "/usr/bin/google-chrome", "/usr/bin/microsoft-edge"];

        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        return new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" }
            .SelectMany(exe => folders.Select(folder => Path.Combine(folder, exe)));
    }
}
