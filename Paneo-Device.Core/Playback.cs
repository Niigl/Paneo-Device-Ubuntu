// What is on screen at a given time. The master already resolved recurrences and time zones,
// so this only picks the latest timeline entry that has started.

using Paneo.Content.V1;

namespace Paneo.Device.Core;

/// <summary>Response of <c>GET /api/player</c>. ScheduleId 0 / no zones = blank screen.</summary>
public sealed record PlayerState(int ScheduleId, string Name, long StartUnixMs, IReadOnlyList<PlayerZone> Zones)
{
    /// <summary>Only while the device waits for its approval.</summary>
    public PendingApproval? Registration { get; init; }
    /// <summary>Only while the Bluetooth setup is open, and only on the device itself.</summary>
    public SetupScreen? Setup { get; init; }
}

/// <param name="Qr">QR code for the app as a data URL.</param>
public sealed record SetupScreen(string Name, string Code, string Qr);

public sealed record PlayerZone(float X, float Y, float Width, float Height, bool Slideshow, IReadOnlyList<PlayerItem> Items);

/// <param name="Kind">"image", "video" or "pdf".</param>
/// <param name="Fit">"contain", "cover" or "fill" (CSS object-fit).</param>
public sealed record PlayerItem(string Url, string Kind, uint DurationSeconds, string Fit, uint PdfPageSeconds);

public static class Playback
{
    public const string FilesPath = "/api/files/";

    static readonly PlayerState Blank = new(0, "", 0, []);

    /// <summary>Extensions the player can show, with their content type.</summary>
    public static IReadOnlyDictionary<string, string> ContentTypes { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".webp"] = "image/webp",
            [".bmp"] = "image/bmp",
            [".mp4"] = "video/mp4",
            [".webm"] = "video/webm",
            [".mov"] = "video/quicktime",
            [".mkv"] = "video/x-matroska",
            [".avi"] = "video/x-msvideo",
            [".pdf"] = "application/pdf",
        };

    public static TimelineEntry? Active(SchedulePlan plan, long nowUnixMs)
    {
        TimelineEntry? active = null;
        foreach (var entry in plan.Timeline)
        {
            // Latest start wins; of equal starts the later one in the list.
            if (entry.StartUnixMs <= nowUnixMs && (active is null || entry.StartUnixMs >= active.StartUnixMs))
                active = entry;
        }
        // An ended entry clears the screen, earlier schedules do not come back.
        return active is null || (active.EndUnixMs != 0 && nowUnixMs >= active.EndUnixMs) ? null : active;
    }

    public static PlayerState At(SchedulePlan plan, DateTimeOffset now)
    {
        var entry = Active(plan, now.ToUnixTimeMilliseconds());
        var schedule = entry is null ? null : plan.Schedules.FirstOrDefault(s => s.ScheduleId == entry.ScheduleId);
        if (entry is null || schedule is null)
            return Blank;

        var files = plan.Files.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var zones = schedule.Zones.Select(z => new PlayerZone(
            z.X, z.Y, z.Width, z.Height, z.Slideshow,
            z.Items.Select(i => ToItem(i, files)).OfType<PlayerItem>().ToList())).ToList();
        return new PlayerState(schedule.ScheduleId, schedule.Name, entry.StartUnixMs, zones);
    }

    /// <summary>Null for files that are missing in the storage or cannot be shown.</summary>
    static PlayerItem? ToItem(ZoneItem item, Dictionary<string, ContentFile> files)
    {
        if (!files.TryGetValue(item.FileKey, out var file)
            || !ContentTypes.TryGetValue(Path.GetExtension(item.FileKey), out var type))
            return null;

        var kind = type.StartsWith("image/", StringComparison.Ordinal) ? "image"
            : type.StartsWith("video/", StringComparison.Ordinal) ? "video"
            : "pdf";
        var fit = item.Fit switch
        {
            ContentFit.Cover => "cover",
            ContentFit.Stretch => "fill",
            _ => "contain",
        };
        return new PlayerItem(FilesPath + ContentStore.FileName(file), kind, item.DurationSeconds, fit, item.PdfPageSeconds);
    }
}
