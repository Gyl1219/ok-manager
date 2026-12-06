using System.Text.Json;
using System.Xml.Linq;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Win32;
using Xunit;

namespace ScriptManager.Tests;

public sealed class SchedulingTests
{
    // 2026-12-07 is a Monday.
    private static readonly DateTime Monday = new(2026, 12, 7);

    private static ScheduledRunTime At(string time, params DayOfWeek[] days) => new()
    {
        Time = time,
        Days = days.Length == 0 ? ScheduledRunTime.AllDays() : days.ToList()
    };

    [Fact]
    public void NextRun_PicksTheEarliestUpcomingSlotAcrossEntries()
    {
        var times = new[] { At("04:30"), At("20:00") };

        Assert.Equal(Monday.AddHours(4.5), ScheduledRunPlanner.NextRun(times, Monday.AddHours(1)));
        Assert.Equal(Monday.AddHours(20), ScheduledRunPlanner.NextRun(times, Monday.AddHours(4.5)));
        Assert.Equal(Monday.AddDays(1).AddHours(4.5), ScheduledRunPlanner.NextRun(times, Monday.AddHours(21)));
    }

    [Fact]
    public void NextRun_RespectsWeekdaysAndSkipsDisabledOrEmptyEntries()
    {
        var weekendOnly = At("09:00", DayOfWeek.Saturday, DayOfWeek.Sunday);
        Assert.Equal(new DateTime(2026, 12, 12, 9, 0, 0), ScheduledRunPlanner.NextRun(new[] { weekendOnly }, Monday));

        var disabled = At("09:00");
        disabled.Enabled = false;
        var noDays = new ScheduledRunTime { Time = "10:00", Days = new() };
        var badTime = new ScheduledRunTime { Time = "25:99" };
        Assert.Null(ScheduledRunPlanner.NextRun(new[] { disabled, noDays, badTime }, Monday));
    }

    [Fact]
    public void FindDueSlot_FiresOnceWithinGraceAndNeverForOldSlots()
    {
        var times = new[] { At("04:30") };
        var grace = ScheduledRunPlanner.MissedRunGrace;

        Assert.Null(ScheduledRunPlanner.FindDueSlot(times, Monday.AddHours(4).AddMinutes(29), null, grace));

        var due = ScheduledRunPlanner.FindDueSlot(times, Monday.AddHours(4).AddMinutes(30), null, grace);
        Assert.Equal(Monday.AddHours(4.5), due);

        // Already fired: not again.
        var fired = ScheduledRunPlanner.FormatSlot(due!.Value);
        Assert.Null(ScheduledRunPlanner.FindDueSlot(times, Monday.AddHours(4).AddMinutes(35), fired, grace));

        // Woke up late but within the grace period: still runs.
        Assert.Equal(Monday.AddHours(4.5), ScheduledRunPlanner.FindDueSlot(times, Monday.AddHours(4).AddMinutes(39), null, grace));

        // Missed by more than the grace period (PC was off): skipped.
        Assert.Null(ScheduledRunPlanner.FindDueSlot(times, Monday.AddHours(5), null, grace));
    }

    [Fact]
    public void FindDueSlot_HandlesSlotsJustAfterMidnight()
    {
        var times = new[] { At("00:05", DayOfWeek.Tuesday) };
        var tuesday = Monday.AddDays(1);
        Assert.Equal(tuesday.AddMinutes(5), ScheduledRunPlanner.FindDueSlot(times, tuesday.AddMinutes(6), "2026-12-06T00:05", ScheduledRunPlanner.MissedRunGrace));
    }

    [Fact]
    public void BuildWakeTriggers_WakesBeforeTheRunAndShiftsDaysAcrossMidnight()
    {
        var times = new[]
        {
            At("04:30", DayOfWeek.Monday, DayOfWeek.Wednesday),
            At("00:01", DayOfWeek.Monday, DayOfWeek.Sunday),
            At("04:30", DayOfWeek.Friday)
        };

        var triggers = ScheduledRunPlanner.BuildWakeTriggers(times, leadMinutes: 2);

        Assert.Equal(2, triggers.Count);
        var morning = triggers.Single(t => t.TimeOfDay == new TimeSpan(4, 28, 0));
        Assert.Equal(new[] { DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday }, morning.Days);

        // 00:01 minus 2 minutes is 23:59 on the previous weekday.
        var midnight = triggers.Single(t => t.TimeOfDay == new TimeSpan(23, 59, 0));
        Assert.Equal(new[] { DayOfWeek.Sunday, DayOfWeek.Saturday }, midnight.Days);
    }

    [Fact]
    public void IsAwaitingRun_OnlyShortlyBeforeTheRun()
    {
        var next = Monday.AddHours(4.5);
        var window = TimeSpan.FromMinutes(4);
        Assert.False(ScheduledRunPlanner.IsAwaitingRun(next, next.AddMinutes(-10), window));
        Assert.True(ScheduledRunPlanner.IsAwaitingRun(next, next.AddMinutes(-3), window));
        Assert.False(ScheduledRunPlanner.IsAwaitingRun(null, next, window));
    }

    [Fact]
    public void SchedulingSettings_RoundTripThroughStateJson()
    {
        var state = new AppState();
        state.Scheduling.Times.Add(At("06:15", DayOfWeek.Monday, DayOfWeek.Friday));
        state.Scheduling.WakeToRun = true;
        state.Scheduling.PowerAction = PostQueuePowerAction.Hibernate;
        state.Scheduling.LastFiredSlot = "2026-12-07T06:15";

        var json = JsonSerializer.Serialize(state, ManifestService.JsonOptions);
        Assert.DoesNotContain("shutdownAfterQueue", json, StringComparison.OrdinalIgnoreCase);

        var loaded = new AppState();
        loaded.CopyFrom(JsonSerializer.Deserialize<AppState>(json, ManifestService.JsonOptions)!);

        var entry = Assert.Single(loaded.Scheduling.Times);
        Assert.Equal("06:15", entry.Time);
        Assert.Equal(new[] { DayOfWeek.Monday, DayOfWeek.Friday }, entry.Days);
        Assert.True(loaded.Scheduling.WakeToRun);
        Assert.Equal(PostQueuePowerAction.Hibernate, loaded.Scheduling.PowerAction);
        Assert.Equal("2026-12-07T06:15", loaded.Scheduling.LastFiredSlot);
    }

    [Fact]
    public void OldStateWithShutdownAfterQueue_BecomesShutdownPowerAction()
    {
        var loaded = new AppState();
        loaded.CopyFrom(JsonSerializer.Deserialize<AppState>("""{ "shutdownAfterQueue": true }""", ManifestService.JsonOptions)!);
        Assert.Equal(PostQueuePowerAction.Shutdown, loaded.Scheduling.PowerAction);
        Assert.False(loaded.ShutdownAfterQueue);
    }

    [Fact]
    public void WakeTaskService_BuildTaskXml_WakesTheComputerOnTheChosenDays()
    {
        var triggers = new[]
        {
            new WakeTrigger(new TimeSpan(4, 28, 0), new[] { DayOfWeek.Monday, DayOfWeek.Friday }),
            new WakeTrigger(new TimeSpan(23, 59, 0), new[] { DayOfWeek.Sunday })
        };

        var xml = WakeTaskService.BuildTaskXml(
            @"PC\User&Name",
            @"C:\OK-Manager\ScriptManager.App.exe",
            WakeTaskService.WakeArgument,
            @"C:\OK-Manager",
            triggers,
            new DateTime(2026, 12, 6));

        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("true", doc.Descendants(ns + "Settings").Single().Element(ns + "WakeToRun")?.Value);
        Assert.Equal("InteractiveToken", doc.Descendants(ns + "Principal").Single().Element(ns + "LogonType")?.Value);
        Assert.Equal("--wake", doc.Descendants(ns + "Exec").Single().Element(ns + "Arguments")?.Value);

        var calendar = doc.Descendants(ns + "CalendarTrigger").ToList();
        Assert.Equal(2, calendar.Count);
        Assert.Equal("2026-12-06T04:28:00", calendar[0].Element(ns + "StartBoundary")?.Value);
        Assert.Equal(
            new[] { "Monday", "Friday" },
            calendar[0].Descendants(ns + "DaysOfWeek").Single().Elements().Select(e => e.Name.LocalName));
        Assert.Equal("2026-12-06T23:59:00", calendar[1].Element(ns + "StartBoundary")?.Value);
        Assert.Equal("1", calendar[1].Descendants(ns + "WeeksInterval").Single().Value);
    }
}
