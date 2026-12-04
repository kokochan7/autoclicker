using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AutoClicker;
using Xunit;

// Some tests watch MacroRunner.PlayingHint, which is static: run test classes one at a time so they don't see each other's runners.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

public static class SettingsTestExtensions
{
    /// <summary>Adds a macro to the first profile (made if needed).</summary>
    public static void AddMacro(this AppSettings s, Macro m)
    {
        s.EnsureProfile();
        s.Profiles[0].Macros.Add(m);
        s.Profiles[0].Sync();
    }
}

public class ProfileTests
{
    private const int Trigger = 0x75; // F6
    private const int Out = 0x45;     // E
    private const int Switch = 0x77;  // F8

    private static Macro KeyMacro(PlaybackMode mode = PlaybackMode.PlayOnce) =>
        new Macro { Name = "m", TriggerKey = Trigger, OutputKey = Out, Mode = mode, DelayMs = 20, HoldMs = 2 };

    private static Profile MakeProfile(string app, int toggleKey, params Macro[] macros)
    {
        var p = new Profile { Name = "p", AppName = app, ToggleKey = toggleKey };
        p.Macros.AddRange(macros);
        return p;
    }

    [Fact]
    public void OldFile_MacrosGoIntoOneProfilePerApp()
    {
        var s = AppSettings.Parse(
            "[app]\nmacros_on=true\n" +
            "[macro]\nname=a\ntrigger=117\noutput=69\n" +
            "[macro]\nname=b\ntrigger=118\noutput=69\napp=Game.exe\n" +
            "[macro]\nname=c\ntrigger=119\noutput=69\napp=game\n" +
            "[macro]\nname=d\ntrigger=120\noutput=69\napp=other.exe\n");
        Assert.Equal(3, s.Profiles.Count);
        Assert.Equal("Default", s.Profiles[0].Name);
        Assert.Equal("", s.Profiles[0].AppName);
        Assert.Equal(new[] { "a" }, s.Profiles[0].Macros.Select(m => m.Name));
        Assert.Equal("Game", s.Profiles[1].Name);
        Assert.Equal(new[] { "b", "c" }, s.Profiles[1].Macros.Select(m => m.Name));
        Assert.All(s.Profiles[1].Macros, m => Assert.True(Macro.SameApp(m.AppName, "game.exe")));
        Assert.Equal("other.exe", s.Profiles[2].AppName);
        Assert.All(s.Profiles, p => { Assert.True(p.Enabled); Assert.Equal(0, p.ToggleKey); });
    }

    [Fact]
    public void EmptyOrMissingFile_HasOneProfile()
    {
        Assert.Single(AppSettings.Parse("").Profiles);
        Assert.Single(AppSettings.Load("/no/such/settings.ini").Profiles);
    }

    [Fact]
    public void Profiles_RoundTrip()
    {
        var s = new AppSettings();
        var a = MakeProfile("game.exe", Switch, KeyMacro(), KeyMacro(PlaybackMode.Toggle));
        a.Name = "Raid = night\\one";
        a.Enabled = false;
        a.Beep = false;
        s.Profiles.Add(a);
        s.Profiles.Add(MakeProfile("", 0));
        var back = AppSettings.Parse(s.Serialize());
        Assert.Equal(2, back.Profiles.Count);
        var p = back.Profiles[0];
        Assert.Equal("Raid = night\\one", p.Name);
        Assert.False(p.Enabled);
        Assert.False(p.Beep);
        Assert.Equal(Switch, p.ToggleKey);
        Assert.Equal("game.exe", p.AppName);
        Assert.Equal(2, p.Macros.Count);
        Assert.All(p.Macros, m => { Assert.Equal("game.exe", m.AppName); Assert.Equal(p.Id, m.ProfileId); });
        Assert.Empty(back.Profiles[1].Macros);
        Assert.True(back.Profiles[1].Beep);
    }

    [Fact]
    public void ToggleKey_SwitchesWholeProfile_AndIsBlocked()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var p = MakeProfile("", Switch, KeyMacro());
        var toggled = new List<bool>();
        e.ProfileToggled += (id, on) => toggled.Add(on);
        e.SetProfiles(new[] { p });

        Assert.True(e.HandleInput(Switch, true));   // blocked
        Assert.True(e.HandleInput(Switch, false));  // and its key-up too
        Assert.False(e.ProfileOn(p.Id));
        Assert.Equal(new[] { false }, toggled);

        Assert.False(e.HandleInput(Trigger, true)); // profile off: trigger does its normal job, nothing plays
        e.HandleInput(Trigger, false);
        e.WaitAllIdle(2000);
        Assert.Equal(0, o.Presses);

        e.HandleInput(Switch, true); e.HandleInput(Switch, false);
        Assert.True(e.ProfileOn(p.Id));
        Assert.True(e.HandleInput(Trigger, true));
        e.HandleInput(Trigger, false);
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void ToggleKey_OnlyWorksWhileProfileAppIsInFront()
    {
        string front = "discord.exe";
        var e = new MacroEngine(new FakeOutput(), () => front);
        var p = MakeProfile("game.exe", Switch, KeyMacro());
        e.SetProfiles(new[] { p });
        Assert.False(e.HandleInput(Switch, true)); // passes through to the other app
        e.HandleInput(Switch, false);
        Assert.True(e.ProfileOn(p.Id));
        front = "Game.exe";
        Assert.True(e.HandleInput(Switch, true));
        e.HandleInput(Switch, false);
        Assert.False(e.ProfileOn(p.Id));
    }

    [Fact]
    public void ToggleKey_OnlyAffectsItsOwnProfile()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var a = MakeProfile("", Switch, KeyMacro());
        var other = KeyMacro();
        other.TriggerKey = 0x76;
        var b = MakeProfile("", 0x78, other);
        e.SetProfiles(new[] { a, b });
        e.HandleInput(Switch, true); e.HandleInput(Switch, false);
        Assert.False(e.ProfileOn(a.Id));
        Assert.True(e.ProfileOn(b.Id));
        Assert.True(e.HandleInput(0x76, true));
        e.HandleInput(0x76, false);
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void SwitchingOff_StopsWhatIsPlaying()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var p = MakeProfile("", Switch, KeyMacro(PlaybackMode.Toggle));
        e.SetProfiles(new[] { p });
        e.HandleInput(Trigger, true); e.HandleInput(Trigger, false);
        Thread.Sleep(100);
        Assert.Equal(1, e.PlayingCount);
        e.HandleInput(Switch, true); e.HandleInput(Switch, false);
        e.WaitAllIdle(2000);
        Assert.Equal(0, e.PlayingCount);
        int after = o.Presses;
        Thread.Sleep(100);
        Assert.Equal(after, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void ImageMacro_DoesNotFireWhileProfileOff()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var m = new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = Out, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 2 };
        var p = MakeProfile("", Switch, m);
        e.SetProfiles(new[] { p });
        e.SetProfileOn(p.Id, false);
        Assert.False(e.FireImage(e.Runners[0]));
        e.SetImageVisible(e.Runners[0], true);
        e.WaitAllIdle(2000);
        Assert.Equal(0, o.Presses);
        e.SetProfileOn(p.Id, true);
        Assert.True(e.FireImage(e.Runners[0]));
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void SavingAgain_KeepsTheLiveOnOffState()
    {
        var e = new MacroEngine(new FakeOutput());
        var p = MakeProfile("", Switch, KeyMacro());
        e.SetProfiles(new[] { p });
        e.HandleInput(Switch, true); e.HandleInput(Switch, false);
        // An edit saved before the UI caught up still says Enabled = true; the key's "off" must win.
        e.SetProfiles(new[] { p });
        Assert.False(e.ProfileOn(p.Id));
    }

    [Fact]
    public void ProfileApp_AppliesToEveryMacro()
    {
        string front = "notepad.exe";
        var o = new FakeOutput();
        var e = new MacroEngine(o, () => front);
        var p = MakeProfile("game.exe", 0, KeyMacro());
        e.SetProfiles(new[] { p });
        Assert.False(e.HandleInput(Trigger, true));
        e.HandleInput(Trigger, false);
        front = "game.exe";
        Assert.True(e.HandleInput(Trigger, true));
        e.HandleInput(Trigger, false);
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void MacrosOff_ToggleKeyDoesNothing()
    {
        var e = new MacroEngine(new FakeOutput());
        var p = MakeProfile("", Switch, KeyMacro());
        e.SetProfiles(new[] { p });
        e.On = false;
        Assert.False(e.HandleInput(Switch, true));
        e.HandleInput(Switch, false);
        Assert.True(e.ProfileOn(p.Id));
    }

    [Fact]
    public void SameKey_AsOnOffAndTrigger_IsOneKeyForEverything()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var repeat = KeyMacro(PlaybackMode.Toggle);
        repeat.TriggerKey = Switch;
        var icon = new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x33, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 2 };
        var p = MakeProfile("", Switch, repeat, icon);
        p.Enabled = false;
        e.SetProfiles(new[] { p });
        Assert.False(e.FireImage(e.Runners[1]));

        // First press: profile on, and the toggle macro starts.
        Assert.True(e.HandleInput(Switch, true));
        Assert.True(e.HandleInput(Switch, false));
        Assert.True(e.ProfileOn(p.Id));
        Thread.Sleep(100);
        Assert.True(e.Runners[0].IsPlaying);
        Assert.True(o.Presses > 0);

        // Second press: profile off, and everything stops.
        e.HandleInput(Switch, true); e.HandleInput(Switch, false);
        Assert.False(e.ProfileOn(p.Id));
        e.WaitAllIdle(2000);
        Assert.Equal(0, e.PlayingCount);
        Assert.False(e.FireImage(e.Runners[1]));
        int after = o.Presses;
        Thread.Sleep(100);
        Assert.Equal(after, o.Presses);
        Assert.True(o.AllReleased);

        // Third press: on and repeating again.
        e.HandleInput(Switch, true); e.HandleInput(Switch, false);
        Thread.Sleep(60);
        Assert.True(e.Runners[0].IsPlaying);
        e.StopAll(); e.WaitAllIdle(2000);
    }
}
