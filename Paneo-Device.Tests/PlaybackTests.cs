using Paneo.Content.V1;

namespace Paneo.Device.Tests;

public class PlaybackTests
{
    static SchedulePlan Plan(params (int Id, long Start, long End)[] entries)
    {
        var plan = new SchedulePlan();
        plan.Timeline.AddRange(entries.Select(e => new TimelineEntry { ScheduleId = e.Id, StartUnixMs = e.Start, EndUnixMs = e.End }));
        return plan;
    }

    [Theory]
    [InlineData(999, 0)]   // nothing has started yet
    [InlineData(1000, 1)]
    [InlineData(1999, 1)]
    [InlineData(2000, 2)]  // the next start replaces the running one
    [InlineData(2500, 0)]  // ended: blank, the earlier schedule does not come back
    [InlineData(3000, 3)]
    public void LatestStartWins(long now, int expected)
    {
        var plan = Plan((1, 1000, 0), (2, 2000, 2500), (3, 3000, 0));
        Assert.Equal(expected, Playback.Active(plan, now)?.ScheduleId ?? 0);
    }

    [Fact]
    public void OfEqualStartsTheLaterEntryWins() =>
        Assert.Equal(2, Playback.Active(Plan((1, 1000, 0), (2, 1000, 0)), 1000)!.ScheduleId);

    [Fact]
    public void StateSkipsFilesThatAreMissingOrCannotBeShown()
    {
        var plan = Plan((7, 1000, 0));
        var zone = new Zone { Width = 100, Height = 100, Slideshow = true };
        zone.Items.Add(new ZoneItem { FileKey = "a.PNG", DurationSeconds = 5, Fit = ContentFit.Stretch });
        zone.Items.Add(new ZoneItem { FileKey = "gone.png", DurationSeconds = 5 });
        zone.Items.Add(new ZoneItem { FileKey = "page.html" });
        var schedule = new ScheduleContent { ScheduleId = 7, Name = "test" };
        schedule.Zones.Add(zone);
        plan.Schedules.Add(schedule);
        var file = new ContentFile { Key = "a.PNG", Version = "v1", Size = 1 };
        plan.Files.Add(file);
        plan.Files.Add(new ContentFile { Key = "page.html", Version = "v1", Size = 1 });

        var item = Assert.Single(Assert.Single(Playback.At(plan, DateTimeOffset.FromUnixTimeMilliseconds(5000)).Zones).Items);

        Assert.Equal(("image", "fill", 5u), (item.Kind, item.Fit, item.DurationSeconds));
        Assert.Equal("/api/files/" + ContentStore.FileName(file), item.Url);
        Assert.EndsWith(".png", item.Url);
    }

    [Fact]
    public void StoreKeepsThePlanAcrossRestartsAndRemovesUnusedFiles()
    {
        var dir = Directory.CreateTempSubdirectory("paneo-content-").FullName;
        try
        {
            var store = new ContentStore(dir);
            var file = new ContentFile { Key = "a.png", Version = "v1", Size = 3 };
            var plan = new SchedulePlan { Revision = "r1" };
            plan.Files.Add(file);
            Directory.CreateDirectory(store.Folder);
            File.WriteAllText(store.PathOf(file), "abc");
            store.Activate(plan);

            var reopened = new ContentStore(dir);
            Assert.Equal("r1", reopened.Plan.Revision);
            Assert.True(reopened.Has(file));

            reopened.Clear();
            Assert.False(File.Exists(reopened.PathOf(file)));
            Assert.Empty(new ContentStore(dir).Plan.Revision);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ANewVersionOfAFileGetsANewName() =>
        Assert.NotEqual(
            ContentStore.FileName(new ContentFile { Key = "a.png", Version = "v1" }),
            ContentStore.FileName(new ContentFile { Key = "a.png", Version = "v2" }));
}
