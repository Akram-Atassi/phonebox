using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>repeat: … endrepeat in a macro: how often, what may stand inside, one run at a time and the time limit. The keyboard is a recorder.</summary>
[Collection("Macro recorders")]
public sealed class MacroRepeatTests : IDisposable
{
    private readonly List<string> _events = [];
    private readonly HashSet<string> _running = [];
    private readonly int _limit = MacroFlow.MaxRepeatMs;
    private Action<string>? _onKey;

    public MacroRepeatTests()
    {
        Shortcuts.TestKeys = k => { lock (_events) _events.Add(k); _onKey?.Invoke(k); };
        Shortcuts.TestType = t => _events.Add("type:" + t);
        MacroFlow.TestRunning = p => _running.Contains(p);
    }

    public void Dispose()
    {
        Shortcuts.TestKeys = null; Shortcuts.TestType = null; MacroFlow.TestRunning = null;
        MacroFlow.MaxRepeatMs = _limit;
    }

    private static Shortcut Macro(string id, params string[] steps) => new() { Id = id, Label = id.ToUpperInvariant(), Cmd = "builtin:macro", Steps = [.. steps] };
    private static AgentConfig Config(params Shortcut[] shortcuts) => new() { Shortcuts = [.. shortcuts] };
    private static string? Run(AgentConfig cfg, string id) => Shortcuts.Run(cfg, id, NullLogger.Instance);
    private static string? Press(AgentConfig cfg, string id) => Shortcuts.Run(cfg, id, NullLogger.Instance, press: true);
    private static string? Run(params string[] steps) => Run(Config(Macro("m", steps)), "m");
    private static string? Problem(AgentConfig cfg) => MacroFlow.Problem(cfg.Shortcuts[0], cfg);

    [Fact(DisplayName = "The steps in between run that many times, those around them once")]
    public void Repeats()
    {
        Assert.Null(Run("keys:a", "repeat:3", "keys:volumedown", "text:x", "endrepeat", "keys:b", "Repeat: 2 ", "keys:c", "ENDREPEAT:", "repeat:1", "keys:d", "endrepeat"));
        Assert.Equal(["a", "volumedown", "type:x", "volumedown", "type:x", "volumedown", "type:x", "b", "c", "c", "d"], _events);
    }

    [Fact(DisplayName = "With an if: around it or inside it: a skipped one runs nothing, and the condition is asked each time")]
    public void WithConditions()
    {
        string[] steps = ["if:running:spotify", "repeat:2", "keys:a", "endrepeat", "else", "repeat:2", "if:!running:obs64", "keys:b", "else", "keys:c", "endif", "endrepeat", "endif", "keys:z"];
        _onKey = k => { if (k == "b") _running.Add("obs64"); }; // from the second time on
        Assert.Null(Run(steps));
        Assert.Equal(["b", "c", "z"], _events);
        _events.Clear(); _running.Add("spotify");
        Assert.Null(Run(steps));
        Assert.Equal(["a", "a", "z"], _events);
    }

    [Theory(DisplayName = "A mistake is named with its step, and nothing runs")]
    [InlineData("step 2: \"repeat:\" needs a number from 1 to 50", "keys:a", "repeat:0", "keys:b", "endrepeat")]
    [InlineData("step 1: \"repeat:\" needs a number from 1 to 50", "repeat:51", "keys:b", "endrepeat")]
    [InlineData("step 1: \"repeat:\" needs a number from 1 to 50", "repeat:-2", "keys:b", "endrepeat")]
    [InlineData("step 1: \"repeat:\" needs a number from 1 to 50", "repeat", "keys:b", "endrepeat")]
    [InlineData("step 2: this repeat: has no endrepeat", "keys:a", "repeat:2", "keys:b")]
    [InlineData("step 2: endrepeat without a matching repeat:", "keys:a", "endrepeat")]
    [InlineData("step 2: a repeat: can't stand inside another one", "repeat:2", "repeat:2", "keys:a", "endrepeat", "endrepeat")]
    [InlineData("step 3: a repeat: can't stand inside another one", "repeat:2", "if:muted", "repeat:2", "keys:a", "endrepeat", "endif", "endrepeat")]
    [InlineData("step 2: this if: has no endif before the endrepeat", "repeat:2", "if:muted", "keys:a", "endrepeat", "endif")]
    [InlineData("step 3: endif without a matching if:", "if:muted", "repeat:2", "endif", "endrepeat")]
    [InlineData("step 3: else without a matching if:", "if:muted", "repeat:2", "else", "endrepeat", "endif")]
    [InlineData("step 2: keys that lock the computer can't be repeated", "repeat:2", "keys:ctrl+c, Super+L", "endrepeat")]
    [InlineData("step 2: keys that lock the computer can't be repeated", "repeat:2", "cmd+ctrl+q", "endrepeat")]
    [InlineData("step 2: keys that lock the computer can't be repeated", "repeat:2", "keys:win+l+win", "endrepeat")]
    [InlineData("step 2: keys that lock the computer can't be repeated", "repeat:2", "keys:ctrl+cmd+ctrl+q", "endrepeat")]
    public void Mistakes(string error, params string[] steps)
    {
        Assert.Equal(error, Run(steps));
        Assert.Equal(error, Problem(Config(Macro("m", steps))));
        Assert.Empty(_events);
    }

    [Theory(DisplayName = "A key that switches power, locks or puts to sleep can't be repeated, also not through a macro or a cycle")]
    [InlineData("builtin:lock", null)]
    [InlineData("builtin:monitor-off", null)]
    [InlineData("builtin:screens", null)]
    [InlineData("builtin:wake", "00:11:22:33:44:55")]
    [InlineData("builtin:keys", "win+l")]
    [InlineData("shutdown.exe", "/s /t 0")]
    [InlineData("systemctl", "suspend")]
    [InlineData("loginctl", "lock-session")]
    [InlineData("rundll32.exe", "user32.dll,LockWorkStation")]
    [InlineData("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0")]
    [InlineData("pmset", "sleepnow")]
    public void NoPower(string cmd, string? args)
    {
        var power = new Shortcut { Id = "p", Label = "Power", Cmd = cmd, Args = args };
        const string why = "step 2: 'Power' switches power, locks the computer or puts it to sleep, which can't be repeated";
        Assert.Equal(why, Problem(Config(Macro("m", "repeat:2", "shortcut:p", "endrepeat"), power)));
        Assert.Equal(why, Run(Config(Macro("m", "repeat:2", "shortcut:p", "endrepeat"), power), "m"));
        Assert.Equal(why, Problem(Config(Macro("m", "repeat:2", "shortcut:b", "endrepeat"), Macro("b", "shortcut:c"), new Shortcut { Id = "c", Label = "C", Cmd = "builtin:cycle", Cycle = ["p"] }, power)));
        // the off side of an on / off key counts too; after the endrepeat it is allowed, as before
        Assert.Equal(why, Problem(Config(Macro("m", "repeat:2", "shortcut:p", "endrepeat"), new Shortcut { Id = "p", Label = "Power", Cmd = "firefox", Toggle = true, OffCmd = cmd, OffArgs = args })));
        Assert.Null(Problem(Config(Macro("m", "repeat:2", "keys:a", "endrepeat", "shortcut:p"), power)));
    }

    [Fact(DisplayName = "Battery care's keys switch the phone's power, so they can't be repeated; an ordinary key can")]
    public void BatteryCare()
    {
        var cfg = Config(Macro("m", "repeat:2", "shortcut:plug", "endrepeat"), new Shortcut { Id = "plug", Label = "Plug", Cmd = "my-plug", Args = "suspended-lamp off" });
        Assert.Null(Problem(cfg));
        cfg.Charge.Method = "shortcuts"; cfg.Charge.OffShortcut = "plug";
        Assert.StartsWith("step 2: 'Plug' switches power", Problem(cfg));
    }

    [Fact(DisplayName = "A macro called inside a repeat: can't repeat by itself, but one called outside it can")]
    public void NotNestedThroughAnotherMacro()
    {
        var inner = Macro("inner", "repeat:2", "keys:i", "endrepeat");
        Assert.Equal("step 2: 'INNER' repeats steps itself, and a repeat: can't stand inside another one", Problem(Config(Macro("m", "repeat:2", "shortcut:inner", "endrepeat"), inner)));
        Assert.Null(Run(Config(Macro("m", "shortcut:inner", "keys:z"), inner), "m"));
        Assert.Equal(["i", "i", "z"], _events);
        // one that calls itself is looked at once
        Assert.StartsWith("step 2: 'M' repeats", Problem(Config(Macro("m", "repeat:2", "shortcut:m", "endrepeat"))));
    }

    [Fact(DisplayName = "A second press while it runs does nothing, also not to an on / off key; a macro without repeat: is as before")]
    public async Task OneRunAtATime()
    {
        var cfg = Config(Macro("m", "repeat:2", "keys:a", "endrepeat"), Macro("caller", "shortcut:m", "keys:after"), Macro("plain", "keys:a"));
        cfg.Shortcuts[0].Toggle = true;
        using var started = new SemaphoreSlim(0);
        using var go = new ManualResetEventSlim();
        _onKey = k => { if (k != "a") return; started.Release(); go.Wait(5000); };
        var first = Task.Run(() => Press(cfg, "m"));
        var plain = Task.FromResult<string?>(null);
        try
        {
            Assert.True(await started.WaitAsync(5000));
            Assert.Null(Press(cfg, "m"));
            Assert.Equal("'M' is still running", Run(cfg, "m")); // a rule or battery care hears that nothing ran
            Assert.Equal("'M' is still running", Shortcuts.Execute(cfg.Shortcuts[0], NullLogger.Instance, cfg)); // Settings' Test button too
            Assert.Equal(["a"], _events);
            Assert.NotEqual(true, Shortcuts.State(cfg.Shortcuts[0], null, null)); // the second press switched nothing
            Assert.Equal("'M' is still running", Run(cfg, "caller"));
            plain = Task.Run(() => Run(cfg, "plain"));
            Assert.True(await started.WaitAsync(5000));
        }
        finally
        {
            // also after a failed check: nothing may still press keys once the recorder is gone
            go.Set();
            await Task.WhenAll(first, plain);
        }
        Assert.Null(await plain);
        Assert.Null(await first);
        Assert.Equal(["a", "a", "a"], _events);
        Assert.True(Shortcuts.State(cfg.Shortcuts[0], null, null));
        Assert.Null(Run(cfg, "caller")); // it can run again
        Assert.Equal("after", _events[^1]);
    }

    [Fact(DisplayName = "The whole macro has a time limit, waits and called macros included; it can run again afterwards, and one without repeat: has none")]
    public void TimeLimit()
    {
        MacroFlow.MaxRepeatMs = 300;
        var cfg = Config(Macro("m", "keys:a", "shortcut:slow", "repeat:50", "keys:b", "endrepeat"), Macro("slow", "wait:10000", "keys:late"), Macro("short", "wait:350", "keys:c"),
            Macro("many", "repeat:50", "keys:n", "endrepeat"), Macro("few", "repeat:2", "keys:f", "endrepeat"));
        var took = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("stopped: a macro with a repeat: may run for 0.3 seconds", Run(cfg, "m"));
        Assert.True(took.ElapsedMilliseconds < 3000, $"{took.ElapsedMilliseconds} ms");
        Assert.Equal(["a"], _events);
        Assert.StartsWith("stopped:", Run(cfg, "many"));
        Assert.InRange(_events.Count(e => e == "n"), 1, 20);
        // a last wait that the limit cuts short is no finished run, so an on / off key does not switch either
        var last = Macro("last", "repeat:1", "endrepeat", "wait:10000");
        last.Toggle = true;
        Assert.StartsWith("stopped:", Run(Config(last), "last"));
        Assert.NotEqual(true, Shortcuts.State(last, null, null));
        Assert.Null(Run(cfg, "short"));
        MacroFlow.MaxRepeatMs = 30_000; // this one is to finish, on a slow computer too
        Assert.Null(Run(cfg, "few"));
        Assert.Equal(["c", "f", "f"], _events.TakeLast(3));
    }

    [Fact(DisplayName = "The limit also ends a long list of keys, between two of them")]
    public void TimeLimitWithinKeys()
    {
        MacroFlow.MaxRepeatMs = 300;
        var sent = 0;
        using (MacroFlow.Enter(Macro("keys-" + Guid.NewGuid().ToString("N"), "repeat:1", "endrepeat")))
            Assert.Throws<InvalidOperationException>(() => KeySender.SendEach(KeySender.Parse(string.Join(",", Enumerable.Repeat("a", 200))), _ => sent++, () => MacroFlow.InTime()));
        Assert.InRange(sent, 1, 10);
        Assert.Null(MacroFlow.Left);
        KeySender.SendEach(KeySender.Parse("a,b"), _ => sent = -1, () => MacroFlow.InTime()); // no limit outside
        Assert.Equal(-1, sent);
    }

#if !WINDOWS
    [Fact(DisplayName = "The limit also ends a long text: the typing tool is stopped, and the macro says why")]
    public void TimeLimitWithinText()
    {
        if (!OperatingSystem.IsLinux()) return; // macOS types by itself, with the same token
        var (find, wayland, tool) = (KeySender.FindTool, KeySender.OnWayland, KeySender.RunTool);
        Shortcuts.TestType = null;
        KeySender.FindTool = name => name == "xdotool" ? "/usr/bin/xdotool" : null;
        KeySender.OnWayland = () => false;
        KeySender.RunTool = (_, _, _, ct) => (ct.WaitHandle.WaitOne(5000) ? KeySender.ToolRun.Failed : KeySender.ToolRun.Ok, "");
        try
        {
            MacroFlow.MaxRepeatMs = 300;
            Assert.StartsWith("stopped: a macro with a repeat:", Run("repeat:2", "text:long", "endrepeat"));
        }
        finally { (KeySender.FindTool, KeySender.OnWayland, KeySender.RunTool) = (find, wayland, tool); }
    }
#endif

    [Fact(DisplayName = "Battery care's 'on' that meets its macro still running is kept, and asked again")]
    public async Task BatteryCareTriesAgain()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.ConfigureShortcuts("""[{"id":"on","label":"On","cmd":"builtin:macro","steps":["repeat:1","keys:o","endrepeat"]},{"id":"off","label":"Off","cmd":"builtin:macro","steps":["keys:f"]}]""", on: "on", off: "off");
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        Assert.True(f.OffNoted);
        using (MacroFlow.Enter(new Shortcut { Id = "on", Label = "On" }))
            Assert.Equal("'On' is still running", await f.Guard.Switch(f.Settings, "on"));
        Assert.True(f.OffNoted);
        Assert.Null(await f.Guard.Switch(f.Settings, "on"));
        Assert.False(f.OffNoted);
        Assert.Equal(["f", "o"], _events);
    }

    [Theory(DisplayName = "An 'off' turned away before anything was done leaves no note; after a step was done the note stays, whatever the labels")]
    [InlineData(false, "Other")]
    [InlineData(true, "Other")]
    [InlineData(false, "Off")]
    [InlineData(true, "Off")]
    public async Task BatteryCareOffThroughABusyMacro(bool actsFirst, string label)
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        var steps = (actsFirst ? "\"keys:f\"," : "\"wait:1\",") + "\"shortcut:other\"";
        f.ConfigureShortcuts($$"""[{"id":"on","label":"On","cmd":"builtin:macro","steps":["keys:o"]},{"id":"off","label":"Off","cmd":"builtin:macro","steps":[{{steps}}]},{"id":"other","label":"{{label}}","cmd":"builtin:macro","steps":["repeat:1","keys:x","endrepeat"]}]""", on: "on", off: "off");
        using (MacroFlow.Enter(new Shortcut { Id = "other" }))
            Assert.Equal($"'{label}' is still running", await f.Guard.Switch(f.Settings, "off"));
        Assert.Equal(actsFirst, f.OffNoted);
        Assert.Equal(actsFirst ? ["f"] : [], _events);
    }

    [Fact(DisplayName = "A cycle that moved on counts as something done, one whose key was busy does not")]
    public void ACycleThatMovedOnIsProgress()
    {
        var u = Guid.NewGuid().ToString("N");
        var busy = Macro("busy-" + u, "repeat:1", "endrepeat");
        Shortcut Cycle(string id, params string[] ids) => new() { Id = id + u, Label = id, Cmd = "builtin:cycle", Cycle = [.. ids] };
        var cfg = Config(Macro("after", "shortcut:moves" + u, "shortcut:" + busy.Id), Macro("first", "shortcut:stays" + u),
            Cycle("moves", "empty", "empty"), Cycle("stays", busy.Id), Macro("empty"), busy);
        using (MacroFlow.Enter(busy))
            foreach (var (id, notStarted) in new[] { ("after", false), ("first", true) })
            {
                var report = new RunReport();
                Assert.NotNull(Shortcuts.Run(cfg, id, NullLogger.Instance, report: report));
                Assert.True(report.Busy);
                Assert.Equal(notStarted, report.NotStarted);
            }
    }

    [Fact(DisplayName = "It is refused when the settings are saved, with the key and the step")]
    public void RefusedOnSave()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-repeat-{Guid.NewGuid():N}.json");
        try
        {
            var store = new ConfigStore(path);
            string Json(string steps) => $$"""{ "shortcuts": [ { "id": "m", "label": "Down", "cmd": "builtin:macro", "steps": [{{steps}}] }, { "id": "l", "label": "Lock", "cmd": "builtin:lock" } ] }""";
            Assert.Null(store.Save(Json("\"repeat:5\", \"keys:volumedown\", \"endrepeat\"")));
            Assert.Equal("Shortcut 'Down': step 1: \"repeat:\" needs a number from 1 to 50", store.Save(Json("\"repeat:500\", \"keys:volumedown\", \"endrepeat\"")));
            Assert.StartsWith("Shortcut 'Down': step 2: 'Lock' switches power", store.Save(Json("\"repeat:5\", \"shortcut:l\", \"endrepeat\"")));
        }
        finally { File.Delete(path); File.Delete(path + ".bak"); }
    }
}
