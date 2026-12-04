using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using AutoClicker;
using Xunit;

public sealed class FakeOutput : IKeyOutput
{
    private readonly object _gate = new object();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    public readonly List<(long ms, int vk, bool down)> Events = new List<(long, int, bool)>();
    private int _held;

    public void Down(int vk) { lock (_gate) { Events.Add((_sw.ElapsedMilliseconds, vk, true)); _held++; Assert.Equal(1, _held); } }
    public void Up(int vk) { lock (_gate) { Events.Add((_sw.ElapsedMilliseconds, vk, false)); _held--; } }

    public int Presses { get { lock (_gate) return Events.Count(e => e.down); } }
    public List<long> PressTimes { get { lock (_gate) return Events.Where(e => e.down).Select(e => e.ms).ToList(); } }
    public bool AllReleased { get { lock (_gate) return Events.Count(e => e.down) == Events.Count(e => !e.down); } }
}

public class EngineTests
{
    private const int Trigger = 0x75; // F6
    private const int Out = 0x45;     // E

    private static (MacroEngine engine, FakeOutput output) Make(PlaybackMode mode, int delay = 50, int count = 3, bool block = true)
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetMacros(new[] { new Macro { Name = "t", TriggerKey = Trigger, OutputKey = Out, DelayMs = delay, HoldMs = 5, Mode = mode, RepeatCount = count, BlockTrigger = block } });
        return (e, o);
    }

    private static void Tap(MacroEngine e) { e.HandleInput(Trigger, true); e.HandleInput(Trigger, false); }

    [Fact]
    public void PlayOnce_PressesOncePerTap()
    {
        var (e, o) = Make(PlaybackMode.PlayOnce, delay: 20);
        Tap(e);
        e.WaitAllIdle(2000);
        Tap(e);
        e.WaitAllIdle(2000);
        Assert.Equal(2, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void PlayMultipleTimes_PressesCountTimes_AndIgnoresPressesWhilePlaying()
    {
        var (e, o) = Make(PlaybackMode.PlayMultipleTimes, delay: 30, count: 4);
        Tap(e);
        Thread.Sleep(10);
        Tap(e); // ignored, still playing
        e.WaitAllIdle(3000);
        Assert.Equal(4, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void Toggle_StartsAndStops_WithDelayBetweenPresses()
    {
        var (e, o) = Make(PlaybackMode.Toggle, delay: 50);
        Tap(e);
        Thread.Sleep(520);
        Tap(e);
        e.WaitAllIdle(2000);
        int n = o.Presses;
        Assert.InRange(n, 9, 12); // about 520/50 + 1
        var t = o.PressTimes;
        for (int i = 1; i < t.Count; i++) Assert.InRange(t[i] - t[i - 1], 30, 90);
        Thread.Sleep(200);
        Assert.Equal(n, o.Presses); // really stopped
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void Toggle_IgnoresWindowsAutoRepeatOfHeldTrigger()
    {
        var (e, o) = Make(PlaybackMode.Toggle, delay: 40);
        e.HandleInput(Trigger, true);
        e.HandleInput(Trigger, true); // OS auto-repeat
        e.HandleInput(Trigger, true);
        e.HandleInput(Trigger, false);
        Thread.Sleep(200);
        Assert.Equal(1, e.PlayingCount); // still on, not toggled off by repeats
        Tap(e);
        e.WaitAllIdle(2000);
        Assert.Equal(0, e.PlayingCount);
    }

    [Fact]
    public void WhileHeld_PlaysOnlyWhileDown()
    {
        var (e, o) = Make(PlaybackMode.WhileHeld, delay: 50);
        e.HandleInput(Trigger, true);
        Thread.Sleep(320);
        e.HandleInput(Trigger, false);
        e.WaitAllIdle(2000);
        int n = o.Presses;
        Assert.InRange(n, 5, 8);
        Thread.Sleep(150);
        Assert.Equal(n, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void Queue_EveryTapAddsAFullRun()
    {
        var (e, o) = Make(PlaybackMode.Queue, delay: 20, count: 3);
        Tap(e); Tap(e); Tap(e);
        Thread.Sleep(30);
        Tap(e);
        e.WaitAllIdle(5000);
        // wait for queue to drain fully (runner may restart for late taps)
        for (int i = 0; i < 100 && e.PlayingCount > 0; i++) Thread.Sleep(20);
        Assert.Equal(12, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void TurningOff_StopsPlayback_AndTriggersPassThrough()
    {
        var (e, o) = Make(PlaybackMode.Toggle, delay: 30);
        Assert.True(e.HandleInput(Trigger, true));
        Assert.True(e.HandleInput(Trigger, false));
        Thread.Sleep(100);
        e.On = false;
        e.WaitAllIdle(2000);
        int n = o.Presses;
        Assert.False(e.HandleInput(Trigger, true));
        Assert.False(e.HandleInput(Trigger, false));
        Thread.Sleep(100);
        Assert.Equal(n, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void KeyUp_IsBlockedOnlyIfKeyDownWasBlocked()
    {
        var (e, _) = Make(PlaybackMode.PlayOnce, delay: 10);
        e.On = false;
        Assert.False(e.HandleInput(Trigger, true)); // down passes through (off)
        e.On = true;
        Assert.False(e.HandleInput(Trigger, false)); // so its up must pass too, or the key sticks
        Assert.True(e.HandleInput(Trigger, true));
        e.On = false;
        Assert.True(e.HandleInput(Trigger, false)); // blocked down -> blocked up, even after turning off
        e.WaitAllIdle(1000);
    }

    [Fact]
    public void BlockTriggerOff_LetsTriggerThrough_ButStillPlays()
    {
        var (e, o) = Make(PlaybackMode.PlayOnce, delay: 10, block: false);
        Assert.False(e.HandleInput(Trigger, true));
        Assert.False(e.HandleInput(Trigger, false));
        e.WaitAllIdle(1000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void OtherKeys_AreIgnored()
    {
        var (e, o) = Make(PlaybackMode.PlayOnce, delay: 10);
        Assert.False(e.HandleInput(0x41, true));
        Assert.False(e.HandleInput(0x41, false));
        Thread.Sleep(50);
        Assert.Equal(0, o.Presses);
    }

    [Fact]
    public void DisabledOrIncompleteMacros_DoNothing()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetMacros(new[]
        {
            new Macro { TriggerKey = Trigger, OutputKey = Out, Enabled = false, Mode = PlaybackMode.PlayOnce },
            new Macro { TriggerKey = Trigger, OutputKey = 0, Mode = PlaybackMode.PlayOnce },
        });
        Assert.False(e.HandleInput(Trigger, true));
        e.HandleInput(Trigger, false);
        Thread.Sleep(50);
        Assert.Equal(0, o.Presses);
    }

    [Fact]
    public void HoldTime_IsAlwaysShorterThanDelay()
    {
        var m = new Macro { DelayMs = 10, HoldMs = 50 };
        Assert.Equal(9, m.EffectiveHoldMs);
        m.DelayMs = 1;
        Assert.Equal(0, m.EffectiveHoldMs);
    }
}

public class SettingsTests
{
    [Fact]
    public void RoundTrip_KeepsEverything()
    {
        var s = new AppSettings { MacrosOn = false };
        s.Profiles.Add(new Profile { ToggleKey = 0x05 });
        s.AddMacro(new Macro { Name = "Spam E = fast\\nice\nline", OutputKey = 0x45, DelayMs = 200, HoldMs = 15, Mode = PlaybackMode.Queue, RepeatCount = 7, BlockTrigger = false, Enabled = false });
        s.AddMacro(new Macro { Name = "Two", OutputKey = 0x01, Mode = PlaybackMode.WhileHeld });
        var back = AppSettings.Parse(s.Serialize());
        Assert.False(back.MacrosOn);
        Assert.Equal(2, back.AllMacros.Count);
        var a = back.AllMacros[0];
        Assert.Equal("Spam E = fast\\nice\nline", a.Name);
        Assert.Equal(0x05, a.TriggerKey);
        Assert.Equal(0x45, a.OutputKey);
        Assert.Equal(200, a.DelayMs);
        Assert.Equal(15, a.HoldMs);
        Assert.Equal(PlaybackMode.Queue, a.Mode);
        Assert.Equal(7, a.RepeatCount);
        Assert.True(a.BlockTrigger); // the master key never reaches the app
        Assert.False(a.Enabled);
        Assert.Equal(PlaybackMode.WhileHeld, back.AllMacros[1].Mode);
    }

    [Fact]
    public void Parse_FixesBadValues()
    {
        var s = AppSettings.Parse("[macro]\ndelay_ms=0\nhold_ms=-5\nrepeat_count=abc\nmode=Banana\ntrigger=1\n[macro]\nmode=99\n");
        Assert.Equal(Macro.MinDelayMs, s.AllMacros[0].DelayMs);
        Assert.Equal(0, s.AllMacros[0].HoldMs);
        Assert.Equal(5, s.AllMacros[0].RepeatCount);
        Assert.Equal(PlaybackMode.Toggle, s.AllMacros[0].Mode);
        Assert.Equal(0, s.AllMacros[0].TriggerKey); // left click is never a trigger
        Assert.Equal(PlaybackMode.Toggle, s.AllMacros[1].Mode);
    }

    [Fact]
    public void SaveAndLoad_File()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ac-test-" + Guid.NewGuid());
        string path = System.IO.Path.Combine(dir, "settings.ini");
        var s = new AppSettings();
        s.AddMacro(new Macro { Name = "x", TriggerKey = 0x75, OutputKey = 0x45 });
        s.Save(path);
        s.AllMacros[0].Name = "y";
        s.Save(path); // overwrite path
        Assert.Equal("y", AppSettings.Load(path).AllMacros[0].Name);
        Assert.Empty(AppSettings.Load(path + ".missing").AllMacros);
        System.IO.Directory.Delete(dir, true);
    }
}
