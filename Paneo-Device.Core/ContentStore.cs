// Scheduled content on disk, so the device keeps playing while the worker is unreachable
// and after a restart.
//
// Layout of <state_dir>/content:
// - plan.json                  the active plan (timeline, layouts, file list)
// - <hash of key+version>.<ext> one file per scheduled file

using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Paneo.Content.V1;

namespace Paneo.Device.Core;

public sealed class ContentStore
{
    const string PlanFile = "plan.json";

    volatile SchedulePlan _plan;

    public ContentStore(string stateDir)
    {
        Folder = Path.GetFullPath(Path.Combine(stateDir, "content"));
        _plan = Load();
    }

    public string Folder { get; }

    /// <summary>The active plan (empty if nothing is scheduled). Treat as read only.</summary>
    public SchedulePlan Plan => _plan;

    /// <summary>Local name of a file: a new version gets a new name, so nothing is overwritten while playing.</summary>
    public static string FileName(ContentFile file)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.Key + "\n" + file.Version)));
        var ext = Path.GetExtension(file.Key).ToLowerInvariant();
        return ext.Length is > 1 and <= 6 && ext[1..].All(char.IsAsciiLetterOrDigit) ? hash + ext : hash;
    }

    public string PathOf(ContentFile file) => Path.Combine(Folder, FileName(file));

    public bool Has(ContentFile file)
    {
        var info = new FileInfo(PathOf(file));
        return info.Exists && info.Length == file.Size;
    }

    /// <summary>Makes a plan active (all its files must be there) and removes files it no longer uses.</summary>
    public void Activate(SchedulePlan plan)
    {
        Directory.CreateDirectory(Folder);
        var target = Path.Combine(Folder, PlanFile);
        File.WriteAllText(target + ".tmp", JsonFormatter.Default.Format(plan));
        File.Move(target + ".tmp", target, overwrite: true);
        _plan = plan;

        var keep = plan.Files.Select(FileName).Append(PlanFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(Folder))
        {
            if (keep.Contains(Path.GetFileName(path)))
                continue;
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Still being played (Windows): removed with the next plan.
            }
        }
    }

    /// <summary>Removes plan and files (the device is no longer allowed to show them).</summary>
    public void Clear()
    {
        if (_plan.Revision.Length == 0 && !Directory.Exists(Folder))
            return;
        Activate(new SchedulePlan());
    }

    SchedulePlan Load()
    {
        try
        {
            var path = Path.Combine(Folder, PlanFile);
            return File.Exists(path) ? JsonParser.Default.Parse<SchedulePlan>(File.ReadAllText(path)) : new SchedulePlan();
        }
        catch (Exception e) when (e is IOException or InvalidProtocolBufferException or InvalidJsonException or UnauthorizedAccessException)
        {
            // Unreadable: start empty, the next sync writes it again.
            return new SchedulePlan();
        }
    }
}
