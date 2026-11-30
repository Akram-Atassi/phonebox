using Microsoft.Extensions.Logging.Abstractions;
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
    [Fact]
    public void OverlappingWindowsActOncePerEvent()
    {
        // N = 60 with meetings at +5 and +35 minutes: both windows are open, so the condition never lets go between them
        var dir = Path.Combine(Path.GetTempPath(), $"phonebox-soon-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PushStore? push = null;
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """{ "rules": [ { "id": "soon", "name": "Soon", "when": "calendar-soon", "value": 60, "then": "notify", "text": "{detail}" } ] }""");
            var cfg = new ConfigStore(path);
            push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(dir, "push.json"));
            var calendar = new CalendarMonitor(cfg, NullLogger<CalendarMonitor>.Instance);
            var engine = new RuleEngine(cfg, push, new SessionMonitor(NullLogger<SessionMonitor>.Instance), new MediaMonitor(NullLogger<MediaMonitor>.Instance),
                new SystemMonitor(NullLogger<SystemMonitor>.Instance), new PrivacyMonitor(NullLogger<PrivacyMonitor>.Instance), calendar,
                new ObsMonitor(cfg, NullLogger<ObsMonitor>.Instance), new QuotaMonitor(NullLogger<QuotaMonitor>.Instance), new GitHubMonitor(NullLogger<GitHubMonitor>.Instance),
                new BatteryMonitor(NullLogger<BatteryMonitor>.Instance), new PingMonitor(), new AudioControl(), NullLogger<RuleEngine>.Instance);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            CalendarEvent At(string title, long start) => new(title, start, start + 30 * Minute, false, null, "Work", "#60a5fa");
            void Feed(params CalendarEvent[] events) =>
                typeof(CalendarMonitor).GetField("_snap", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(calendar, new CalendarSnapshot(events, now, []));
            List<string?> Notes(long seq) => push.Since(seq).Where(e => e.Kind == "notify").Select(e => e.Data!.Value.GetProperty("text").GetString()).ToList();

            var seq = push.Seq;
            Feed(At("Standup", now + 5 * Minute), At("Design review", now + 35 * Minute));
            engine.Evaluate();
            engine.Evaluate(); // the same event: no second action
            Assert.Equal(["Standup"], Notes(seq));
            Assert.Contains("soon", engine.Active());

            seq = push.Seq;
            Feed(At("Standup", now - Minute), At("Design review", now + 29 * Minute)); // the standup began
            engine.Evaluate();
            engine.Evaluate();
            Assert.Equal(["Design review"], Notes(seq));

            seq = push.Seq;
            Feed(At("Standup", now - Minute), At("Design review", now + 29 * Minute), At("Standup", now + 40 * Minute)); // same title, later start
            engine.Evaluate();
            Assert.Empty(Notes(seq)); // still the review coming up first
        }
        finally
        {
            push?.Dispose();
            Directory.Delete(dir, true);
        }
    }
}
