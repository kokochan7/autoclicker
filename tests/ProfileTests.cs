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
    }
}

/// <summary>Counts presses from several macros at once (FakeOutput insists only one key is down at a time).</summary>
public sealed class SharedOutput : IKeyOutput
{
    private int _downs, _ups;
    public void Down(int vk) => Interlocked.Increment(ref _downs);
    public void Up(int vk) => Interlocked.Increment(ref _ups);
    public int Presses => Volatile.Read(ref _downs);
    public bool AllReleased => Volatile.Read(ref _downs) == Volatile.Read(ref _ups);
}

public class ProfileTests
{
    private const int Out = 0x45;     // E
    private const int Master = 0x77;  // F8

    private static Macro KeyMacro(PlaybackMode mode = PlaybackMode.PlayOnce, string name = "m") =>
        new Macro { Name = name, OutputKey = Out, Mode = mode, DelayMs = 20, HoldMs = 2 };

    private static Macro ImageMacro() =>
        new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x33, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 2 };

    private static Profile MakeProfile(string app, int masterKey, bool on, params Macro[] macros)
    {
        var p = new Profile { Name = "p", AppName = app, ToggleKey = masterKey, Enabled = on };
        p.Macros.AddRange(macros);
        return p;
    }

    private static void Tap(MacroEngine e, int vk) { e.HandleInput(vk, true); e.HandleInput(vk, false); }

    // ───────────── Settings and migration ─────────────

    [Fact]
    public void OldFile_MacrosGoIntoOneProfilePerApp_AndTriggersBecomeMasterKeys()
    {
        var s = AppSettings.Parse(
            "[app]\nmacros_on=true\n" +
            "[macro]\nname=a\ntrigger=117\noutput=69\n" +
            "[macro]\nname=b\ntrigger=118\noutput=69\napp=Game.exe\n" +
            "[macro]\nname=c\ntrigger=118\noutput=69\napp=game\n" +
            "[macro]\nname=d\ntrigger=120\noutput=69\napp=other.exe\n");
        Assert.Equal(3, s.Profiles.Count);
        Assert.Equal("Default", s.Profiles[0].Name);
        Assert.Equal("", s.Profiles[0].AppName);
        Assert.Equal(117, s.Profiles[0].ToggleKey);
        Assert.Equal(new[] { "a" }, s.Profiles[0].Macros.Select(m => m.Name));
        Assert.Equal("Game", s.Profiles[1].Name);
        Assert.Equal(118, s.Profiles[1].ToggleKey);
        Assert.Equal(new[] { "b", "c" }, s.Profiles[1].Macros.Select(m => m.Name));
        Assert.All(s.Profiles[1].Macros, m => Assert.True(Macro.SameApp(m.AppName, "game.exe")));
        Assert.Equal("other.exe", s.Profiles[2].AppName);
        // Only key macros: they start off, so the first press starts them like it used to.
        Assert.All(s.Profiles, p => Assert.False(p.Enabled));
        Assert.All(s.AllMacros, m => Assert.Equal(s.Profiles.First(p => p.Macros.Contains(m)).ToggleKey, m.TriggerKey));
    }

    [Fact]
    public void OldProfile_WithDifferentTriggerKeys_SplitsByKey()
    {
        // A profile from the version before master keys: on/off key F8, a key macro on Mouse 4, one on F8, and an image macro.
        var s = AppSettings.Parse(
            "[profile]\nname=Diablo IV\nenabled=true\napp=Diablo IV.exe\ntoggle_key=119\nbeep=false\n" +
            "[macro]\nname=Press 3\ntrigger=5\noutput=52\nmode=Toggle\n" +
            "[macro]\nname=Same key\ntrigger=119\noutput=53\n" +
            "[macro]\nname=icon\nsource=Image\nimage=a.png\noutput=49\nmode=PlayOnce\n");
        Assert.Equal(2, s.Profiles.Count);
        var main = s.Profiles[0];
        Assert.Equal(119, main.ToggleKey);
        Assert.True(main.Enabled);
        Assert.Equal(new[] { "Same key", "icon" }, main.Macros.Select(m => m.Name));
        var split = s.Profiles[1];
        Assert.Equal("Diablo IV (Mouse 4 (back))", split.Name);
        Assert.Equal(5, split.ToggleKey);
        Assert.Equal("Diablo IV.exe", split.AppName);
        Assert.False(split.Beep);
        Assert.False(split.Enabled);
        Assert.Equal("Press 3", split.Macros.Single().Name);
        Assert.Equal(5, split.Macros[0].TriggerKey);
    }

    [Fact]
    public void LastVersionsSetup_SameKeyForBoth_StaysOneProfile()
    {
        var s = AppSettings.Parse(
            "[profile]\nname=Diablo IV\nenabled=false\ntoggle_key=5\n" +
            "[macro]\nname=Press 3\ntrigger=5\noutput=52\nmode=Toggle\n" +
            "[macro]\nname=icon\nsource=Image\nimage=a.png\noutput=49\n");
        var p = Assert.Single(s.Profiles);
        Assert.Equal(5, p.ToggleKey);
        Assert.False(p.Enabled);
        Assert.Equal(2, p.Macros.Count);
    }

    [Fact]
    public void EmptyOrMissingFile_HasOneProfile()
    {
        Assert.Single(AppSettings.Parse("").Profiles);
        Assert.Single(AppSettings.Load("/no/such/settings.ini").Profiles);
    }

    [Fact]
    public void Profiles_RoundTrip_AndMacrosNoLongerSaveATrigger()
    {
        var s = new AppSettings();
        var a = MakeProfile("game.exe", Master, false, KeyMacro(), KeyMacro(PlaybackMode.Toggle), ImageMacro());
        a.Name = "Raid = night\\one";
        a.Beep = false;
        s.Profiles.Add(a);
        s.Profiles.Add(MakeProfile("", 0, true));
        string text = s.Serialize();
        Assert.DoesNotContain("trigger=", text);
        var back = AppSettings.Parse(text);
        Assert.Equal(2, back.Profiles.Count);
        var p = back.Profiles[0];
        Assert.Equal("Raid = night\\one", p.Name);
        Assert.False(p.Enabled);
        Assert.False(p.Beep);
        Assert.Equal(Master, p.ToggleKey);
        Assert.Equal("game.exe", p.AppName);
        Assert.Equal(3, p.Macros.Count);
        Assert.All(p.Macros, m => { Assert.Equal("game.exe", m.AppName); Assert.Equal(p.Id, m.ProfileId); Assert.Equal(Master, m.TriggerKey); });
        Assert.Empty(back.Profiles[1].Macros);
        Assert.True(back.Profiles[1].Enabled);
    }

    // ───────────── The master key ─────────────

    [Fact]
    public void MasterKey_StartsEveryMacro_ThenStopsEverything()
    {
        var o = new SharedOutput();
        var e = new MacroEngine(o);
        var p = MakeProfile("", Master, false, KeyMacro(PlaybackMode.Toggle, "a"), KeyMacro(PlaybackMode.Toggle, "b"), ImageMacro());
        e.SetProfiles(new[] { p });
        Assert.False(e.FireImage(e.Runners[2]));

        // First press: profile on, both key macros start, images can fire.
        Assert.True(e.HandleInput(Master, true));   // blocked
        Assert.True(e.HandleInput(Master, false));  // and its key-up too
        Assert.True(e.ProfileOn(p.Id));
        Thread.Sleep(80);
        Assert.Equal(2, e.PlayingCount);

        // Second press: profile off, everything stops.
        Tap(e, Master);
        Assert.False(e.ProfileOn(p.Id));
        e.WaitAllIdle(2000);
        Assert.Equal(0, e.PlayingCount);
        Assert.False(e.FireImage(e.Runners[2]));
        int after = o.Presses;
        Thread.Sleep(80);
        Assert.Equal(after, o.Presses);
        Assert.True(o.AllReleased);

        // Third press: on and playing again.
        Tap(e, Master);
        Thread.Sleep(60);
        Assert.Equal(2, e.PlayingCount);
        e.StopAll(); e.WaitAllIdle(2000);
    }

    [Fact]
    public void MasterKey_PlayOnce_PressesOncePerSwitchOn()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetProfiles(new[] { MakeProfile("", Master, false, KeyMacro()) });
        Tap(e, Master); e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
        Tap(e, Master); e.WaitAllIdle(2000);   // switches off: nothing
        Assert.Equal(1, o.Presses);
        Tap(e, Master); e.WaitAllIdle(2000);
        Assert.Equal(2, o.Presses);
    }

    [Fact]
    public void NoMasterKey_KeyMacrosNeverStart()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var m = KeyMacro();
        m.TriggerKey = 0x75;  // a leftover own trigger is replaced by the (empty) master key
        e.SetProfiles(new[] { MakeProfile("", 0, true, m) });
        Assert.False(e.HandleInput(0x75, true));
        e.HandleInput(0x75, false);
        e.WaitAllIdle(2000);
        Assert.Equal(0, o.Presses);
    }

    [Fact]
    public void MasterKey_OnlyWorksWhileProfileAppIsInFront()
    {
        string front = "discord.exe";
        var o = new FakeOutput();
        var e = new MacroEngine(o, () => front);
        var p = MakeProfile("game.exe", Master, false, KeyMacro());
        e.SetProfiles(new[] { p });
        Assert.False(e.HandleInput(Master, true)); // passes through to the other app
        e.HandleInput(Master, false);
        Assert.False(e.ProfileOn(p.Id));
        front = "Game.exe";
        Assert.True(e.HandleInput(Master, true));
        e.HandleInput(Master, false);
        Assert.True(e.ProfileOn(p.Id));
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void MasterKey_OnlyAffectsItsOwnProfile()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var a = MakeProfile("", Master, false, KeyMacro());
        var b = MakeProfile("", 0x78, false, KeyMacro());
        e.SetProfiles(new[] { a, b });
        Tap(e, Master);
        Assert.True(e.ProfileOn(a.Id));
        Assert.False(e.ProfileOn(b.Id));
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void ImageMacro_DoesNotFireWhileProfileOff()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var p = MakeProfile("", Master, true, ImageMacro());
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
        var p = MakeProfile("", Master, true, KeyMacro());
        e.SetProfiles(new[] { p });
        Tap(e, Master);
        // An edit saved before the UI caught up still says Enabled = true; the key's "off" must win.
        e.SetProfiles(new[] { p });
        Assert.False(e.ProfileOn(p.Id));
    }

    [Fact]
    public void MacrosOff_MasterKeyDoesNothing()
    {
        var e = new MacroEngine(new FakeOutput());
        var p = MakeProfile("", Master, false, KeyMacro());
        e.SetProfiles(new[] { p });
        e.On = false;
        Assert.False(e.HandleInput(Master, true));
        e.HandleInput(Master, false);
        Assert.False(e.ProfileOn(p.Id));
    }

    [Fact]
    public void StatusBarSettings_RoundTrip_AndDefaultOn()
    {
        var s = new AppSettings();
        s.Profiles.Add(new Profile { Name = "a", ToggleKey = Master, ShowBar = false, BarLocked = true, BarX = -1500, BarY = 40 });
        s.Profiles.Add(new Profile { Name = "b", ToggleKey = Master });
        var back = AppSettings.Parse(s.Serialize());
        Assert.False(back.Profiles[0].ShowBar);
        Assert.True(back.Profiles[0].BarLocked);
        Assert.Equal(-1500, back.Profiles[0].BarX);
        Assert.Equal(40, back.Profiles[0].BarY);
        Assert.True(back.Profiles[1].ShowBar);
        Assert.False(back.Profiles[1].BarLocked);
        Assert.Equal(int.MinValue, back.Profiles[1].BarX); // not placed yet: goes to the top centre
        // Files from before the bar existed show it.
        Assert.True(AppSettings.Parse("[profile]\nname=x\ntoggle_key=5\n").Profiles[0].ShowBar);
    }

    [Fact]
    public void AppOptions_RoundTrip_Defaults_AndReset()
    {
        var fresh = AppSettings.Parse("[app]\nmacros_on=true\n");
        Assert.True(fresh.CloseToTray);
        Assert.False(fresh.StartInTray);
        Assert.True(fresh.Beeps);
        Assert.True(fresh.ShowBars);
        Assert.Equal(90, fresh.DefaultMatchPercent);
        Assert.Equal(200, fresh.DefaultScanMs);

        var s = new AppSettings { CloseToTray = false, StartInTray = true, Beeps = false, ShowBars = false, DefaultMatchPercent = 82, DefaultScanMs = 120 };
        s.EnsureProfile();
        var back = AppSettings.Parse(s.Serialize());
        Assert.False(back.CloseToTray);
        Assert.True(back.StartInTray);
        Assert.False(back.Beeps);
        Assert.False(back.ShowBars);
        Assert.Equal(82, back.DefaultMatchPercent);
        Assert.Equal(120, back.DefaultScanMs);

        back.ResetOptions();
        Assert.True(back.CloseToTray);
        Assert.False(back.StartInTray);
        Assert.True(back.Beeps);
        Assert.Equal(90, back.DefaultMatchPercent);
        Assert.Single(back.Profiles); // profiles and macros are kept

        var clamped = AppSettings.Parse("[app]\ndefault_match_percent=5\ndefault_scan_ms=999999\n");
        Assert.Equal(Macro.MinMatchPercent, clamped.DefaultMatchPercent);
        Assert.Equal(Macro.MaxScanMs, clamped.DefaultScanMs);
    }
}
