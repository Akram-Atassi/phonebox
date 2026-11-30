using PhoneBox.Agent;
using Xunit;

/// <summary>The "a calendar event starts in N minutes" condition (#982).</summary>
public sealed class CalendarSoonRuleTests
{
    private const long Now = 1_800_000_000_000;
    private const long Minute = 60_000;

    private static CalendarEvent Event(string title, long startsIn, bool allDay = false) =>
        new(title, Now + startsIn, Now + startsIn + 30 * Minute, allDay, null, "Work", "#60a5fa");

    [Theory]
    [InlineData(10 * Minute, true)]      // exactly N minutes before: the window opens
    [InlineData(10 * Minute + 1, false)] // a millisecond earlier: not yet
    [InlineData(1, true)]                // until the start
    [InlineData(0, false)]               // it has started: "a calendar event is on" takes over
    [InlineData(-5 * Minute, false)]     // already running
    public void HoldsFromNMinutesBeforeTheStartUntilTheStart(long startsIn, bool holds)
    {
        var ev = CalendarMonitor.StartingSoon([Event("Standup", startsIn)], [], 10, Now);
        Assert.Equal(holds, ev is not null);
    }

    [Fact]
    public void AllDayEventsDoNotCount()
    {
        Assert.Null(CalendarMonitor.StartingSoon([Event("Holiday", 5 * Minute, allDay: true)], [], 10, Now));
    }

    [Fact]
    public void TheSoonestMatchingEventIsTheDetail()
    {
        var events = new[] { Event("Lunch", 8 * Minute), Event("Design review", 9 * Minute), Event("1:1 call", 3 * Minute) };
        Assert.Equal("1:1 call", CalendarMonitor.StartingSoon(events, [], 10, Now)?.Title);
        Assert.Equal("Design review", CalendarMonitor.StartingSoon(events, ["REVIEW", "standup"], 10, Now)?.Title);
        Assert.Null(CalendarMonitor.StartingSoon(events, ["retro"], 10, Now));
    }

    [Fact]
    public void ARecurringEventCountsForEachOccurrence()
    {
        // weekly at 09:00 UTC from Monday 5 January 2026; the occurrence of 12 January is the one coming up
        var feed = "BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:standup\nDTSTART:20260105T090000Z\nDTEND:20260105T091500Z\nRRULE:FREQ=WEEKLY\nSUMMARY:Standup\nEND:VEVENT\nEND:VCALENDAR\n";
        var from = new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc);
        var events = Ics.Parse(feed, from, from.AddDays(14)).ToList();
        long At(int day, int hour, int minute) => new DateTimeOffset(2026, 1, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        Assert.Equal(At(12, 9, 0), CalendarMonitor.StartingSoon(events, [], 15, At(12, 8, 50))?.Start);
        Assert.Null(CalendarMonitor.StartingSoon(events, [], 15, At(12, 9, 5)));  // that one started
        Assert.Equal(At(19, 9, 0), CalendarMonitor.StartingSoon(events, [], 15, At(19, 8, 45))?.Start);
        Assert.Null(CalendarMonitor.StartingSoon(events, [], 15, At(15, 8, 50))); // no occurrence that Thursday
    }

    [Theory]
    [InlineData(null, 10)] // the default
    [InlineData(0.0, 1)]
    [InlineData(7.6, 8)]
    [InlineData(500.0, 120)]
    public void TheMinutesAreOneToTwoHours(double? value, int expected) =>
        Assert.Equal(expected, RuleEngine.CalendarSoonMinutes(value));

    [Fact]
    public void TheSavedMinutesAreClampedAndTheTriggerIsKnown()
    {
        Assert.Contains("calendar-soon", RuleConfig.Triggers);
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-cfg-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{ "rules": [ { "when": "calendar-soon", "value": 600, "then": "notify" }, { "when": "calendar-soon", "value": 0, "then": "notify" }, { "when": "calendar-soon", "then": "notify" } ] }""");
        try
        {
            var rules = new ConfigStore(path).Get().Rules;
            Assert.Equal(3, rules.Count); // not dropped as an unknown trigger
            Assert.Equal(120, rules[0].Value);
            Assert.Equal(1, rules[1].Value);
            Assert.Null(rules[2].Value); // no value: 10 minutes when checked
        }
        finally { File.Delete(path); }
    }
}
