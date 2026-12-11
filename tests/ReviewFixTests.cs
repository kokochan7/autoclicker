using System;
using System.IO;
using System.Threading;
using AutoClicker;
using Xunit;

public class ReviewFixTests
{
    private static Macro ImageMacro(PlaybackMode mode) =>
        new Macro { Name = "t", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x45, Mode = mode, DelayMs = 20, HoldMs = 2 };

    [Fact]
    public void RetiredRunner_NeverStarts_SoMacrosOffReallyStopsEverything()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var m = ImageMacro(PlaybackMode.Toggle);
        e.SetMacros(new[] { m });
        var old = e.Runners[0];
        m.ScanMs = 300;                   // a real change: the runner is replaced
        e.SetMacros(new[] { m });
        Assert.NotSame(old, e.Runners[0]);
        e.SetImageVisible(old, true);     // a check still holding the old runner
        Assert.False(e.FireImage(old));
        old.TriggerDown();
        Thread.Sleep(80);
        Assert.Equal(0, o.Presses);
        Assert.False(old.IsPlaying);
    }

    [Fact]
    public void UnrelatedEdits_KeepAPlayingMacroRunning()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var playing = new Macro { Name = "a", TriggerKey = 0x75, OutputKey = 0x45, Mode = PlaybackMode.Toggle, DelayMs = 20, HoldMs = 2 };
        var other = new Macro { Name = "b", TriggerKey = 0x76, OutputKey = 0x46, Mode = PlaybackMode.Toggle, DelayMs = 20 };
        e.SetMacros(new[] { playing, other });
        e.HandleInput(0x75, true); e.HandleInput(0x75, false);
        Thread.Sleep(60);
        var runner = e.Runners[0];

        playing.Name = "renamed";          // the name doesn't affect playback
        other.DelayMs = 500;               // a different macro changed
        e.SetMacros(new[] { playing, other });
        Assert.Same(runner, e.Runners[0]);
        Assert.True(runner.IsPlaying);
        Assert.Equal("renamed", runner.Macro.Name);

        playing.DelayMs = 30;              // this macro's own playback changed: restarted
        e.SetMacros(new[] { playing, other });
        Assert.False(runner.IsPlaying);
        e.StopAll(); e.WaitAllIdle(2000);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void DeletingAMacro_RetiresIt()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var a = new Macro { Name = "a", TriggerKey = 0x75, OutputKey = 0x45, Mode = PlaybackMode.Toggle, DelayMs = 20 };
        e.SetMacros(new[] { a });
        e.HandleInput(0x75, true); e.HandleInput(0x75, false);
        var r = e.Runners[0];
        e.SetMacros(new Macro[0]);
        Assert.True(r.IsRetired);
        Assert.True(r.WaitIdle(2000));
        int n = o.Presses; Thread.Sleep(80);
        Assert.Equal(n, o.Presses);
    }

    [Fact]
    public void WhileHeldImage_RestartsRightAway_WhenTheIconComesBack()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetMacros(new[] { ImageMacro(PlaybackMode.WhileHeld) });
        var r = e.Runners[0];
        e.SetImageVisible(r, true);
        Thread.Sleep(50);
        e.SetImageVisible(r, false);
        e.SetImageVisible(r, true);       // back immediately, while the last press may still be finishing
        Assert.True(r.IsPlaying);
        Thread.Sleep(80);
        e.SetImageVisible(r, false);
        e.WaitAllIdle(2000);
        Assert.True(o.Presses >= 4);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void PlayingHint_IsBalanced()
    {
        int level = 0, max = 0;
        MacroRunner.PlayingHint = on => { lock (typeof(ReviewFixTests)) { level += on ? 1 : -1; max = Math.Max(max, level); } };
        try
        {
            var o = new FakeOutput();
            var e = new MacroEngine(o);
            e.SetMacros(new[] { new Macro { Name = "a", TriggerKey = 0x75, OutputKey = 0x45, Mode = PlaybackMode.PlayMultipleTimes, RepeatCount = 3, DelayMs = 10, HoldMs = 1 } });
            for (int i = 0; i < 5; i++) { e.HandleInput(0x75, true); e.HandleInput(0x75, false); e.WaitAllIdle(2000); }
            Thread.Sleep(30);
            Assert.Equal(0, level);
            Assert.Equal(1, max);
        }
        finally { MacroRunner.PlayingHint = null; }
    }

    [Fact]
    public void Settings_KeepNewOptions_AndStoreOwnImagesByName()
    {
        var s = new AppSettings();
        string own = Path.Combine(AppSettings.ImagesFolder, "image-1.png");
        s.AddMacro(new Macro { Name = "m", Source = TriggerSource.Image, ImagePath = own, OutputKey = 0x45, Tolerant = true, AnySize = true, FastCapture = true });
        string text = s.Serialize();
        Assert.Contains("image=@images", text);
        Assert.DoesNotContain(AppSettings.ImagesFolder, text);
        var back = AppSettings.Parse(text).AllMacros[0];
        Assert.Equal(own, back.ImagePath);
        Assert.True(back.Tolerant && back.AnySize && back.FastCapture);
    }

    [Fact]
    public void MasterKey_IgnoresOsAutoRepeat_SoWhileHeldAndToggleStayStable()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        var p = new Profile { Name = "p", ToggleKey = 0x77, Enabled = false };
        p.Macros.Add(new Macro { Name = "hold", OutputKey = 0x45, Mode = PlaybackMode.WhileHeld, DelayMs = 30, HoldMs = 2 });
        e.SetProfiles(new[] { p });
        int toggleEvents = 0;
        e.ProfileToggled += (_, __) => toggleEvents++;

        // First down turns profile on and starts WhileHeld; OS repeats while held must be blocked without re-toggling.
        Assert.True(e.HandleInput(0x77, true));
        Assert.True(e.HandleInput(0x77, true));
        Assert.True(e.HandleInput(0x77, true));
        Assert.True(e.HandleInput(0x77, true));
        Assert.True(e.ProfileOn(p.Id));
        Assert.Equal(1, toggleEvents);
        Thread.Sleep(110);
        Assert.True(o.Presses >= 2);

        // Releasing stops WhileHeld cleanly; next distinct tap turns profile off.
        Assert.True(e.HandleInput(0x77, false));
        e.WaitAllIdle(2000);
        Assert.Equal(0, e.PlayingCount);
        Assert.True(o.AllReleased);

        Assert.True(e.HandleInput(0x77, true));
        Assert.True(e.HandleInput(0x77, false));
        Assert.False(e.ProfileOn(p.Id));
        Assert.Equal(2, toggleEvents);
    }

    [Fact]
    public void RapidStartStopAndRetire_NeverThrowsOrLeaksPlayingState()
    {
        var o = new SharedOutput();
        var e = new MacroEngine(o);
        for (int round = 0; round < 15; round++)
        {
            var m = new Macro { Name = "r" + round, TriggerKey = 0x75, OutputKey = 0x45, Mode = PlaybackMode.Toggle, DelayMs = 15, HoldMs = 2 };
            e.SetMacros(new[] { m });
            e.HandleInput(0x75, true);
            e.HandleInput(0x75, false);
            Thread.Sleep(5);
            e.HandleInput(0x75, true);
            e.HandleInput(0x75, false);
        }
        e.SetMacros(new Macro[0]);
        e.WaitAllIdle(2000);
        Assert.Equal(0, e.PlayingCount);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void SameApp_FastPathMatchesCleanedNames()
    {
        Assert.True(Macro.SameApp("Diablo IV.exe", "diablo iv.EXE"));
        Assert.False(Macro.SameApp("game.exe", "other.exe"));
        Assert.True(Macro.SameApp("  C:\\Games\\game.exe ", "game"));
        Assert.False(Macro.SameApp("", "game.exe"));
    }

    [Fact]
    public void ClickPause_PulsesOnLeftClickDown_ResumesWhileHeld_AndDefersImageFire()
    {
        long now = 1000;
        string front = "game.exe";
        var o = new SharedOutput();
        var e = new MacroEngine(o, () => front, () => now);
        var p = new Profile { Name = "D4", AppName = "game.exe", ToggleKey = 0x77, Enabled = false, ClickPauseMs = 400 };
        p.Macros.Add(new Macro { Name = "spam", OutputKey = 0x45, Mode = PlaybackMode.Toggle, DelayMs = 20, HoldMs = 2 });
        p.Macros.Add(new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x33, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 2 });
        e.SetProfiles(new[] { p });

        // Start profile via master key.
        e.HandleInput(0x77, true);
        e.HandleInput(0x77, false);
        Thread.Sleep(70);
        Assert.True(o.Presses >= 2);

        // Left Click down while game is in front: click passes through (false) and pauses profile for 400 ms.
        Assert.False(e.HandleInput(KeyNames.VK_LBUTTON, true));
        Assert.True(e.ProfileClickPaused(p.Id));
        Assert.False(e.FireImage(e.Runners[1])); // image fire deferred during pause
        Thread.Sleep(50); // let any press already in flight finish
        int pausedCount = o.Presses;
        Thread.Sleep(90);
        Assert.Equal(pausedCount, o.Presses); // no presses sent during pause

        // Even while Left Click is STILL held down, once 400 ms elapses, skills resume and image triggers fire.
        now += 400;
        Assert.False(e.ProfileClickPaused(p.Id));
        Thread.Sleep(90);
        Assert.True(o.Presses > pausedCount);
        Assert.True(e.FireImage(e.Runners[1]));

        // Release Left Click, switch to another app: clicking in another app does not pause the game profile.
        Assert.False(e.HandleInput(KeyNames.VK_LBUTTON, false));
        front = "discord.exe";
        Assert.False(e.HandleInput(KeyNames.VK_LBUTTON, true));
        Assert.False(e.ProfileClickPaused(p.Id));
        e.HandleInput(KeyNames.VK_LBUTTON, false);

        e.StopAll();
        e.WaitAllIdle(2000);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void ClickPause_RoundTripsAndClampsInSettings()
    {
        var s = new AppSettings();
        s.Profiles.Add(new Profile { Name = "D4", ClickPauseMs = 400 });
        s.Profiles.Add(new Profile { Name = "Other", ClickPauseMs = 0 });
        string text = s.Serialize();
        Assert.Contains("click_pause_ms=400", text);
        var back = AppSettings.Parse(text);
        Assert.Equal(400, back.Profiles[0].ClickPauseMs);
        Assert.Equal(0, back.Profiles[1].ClickPauseMs);

        Assert.Equal(0, AppSettings.Parse("[profile]\nclick_pause_ms=-50\n").Profiles[0].ClickPauseMs);
        Assert.Equal(Profile.MaxClickPauseMs, AppSettings.Parse("[profile]\nclick_pause_ms=99999\n").Profiles[0].ClickPauseMs);
    }

    [Fact]
    public void SelectedProfile_RoundTripsAndClampsInSettings()
    {
        var s = new AppSettings { SelectedProfile = 1 };
        s.Profiles.Add(new Profile { Name = "A" });
        s.Profiles.Add(new Profile { Name = "B" });
        string text = s.Serialize();
        Assert.Contains("selected_profile=1", text);
        Assert.Equal(1, AppSettings.Parse(text).SelectedProfile);

        // Out-of-range selected_profile clamps cleanly into valid profile indices.
        Assert.Equal(0, AppSettings.Parse("[app]\nselected_profile=5\n[profile]\nname=Only\n").SelectedProfile);
        Assert.Equal(0, AppSettings.Parse("[app]\nselected_profile=-2\n[profile]\nname=Only\n").SelectedProfile);
    }
}

public class MatcherOptionTests
{
    private static PixelImage Icon()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "assets", "snowflake-icon.bin"));
        int w = BitConverter.ToInt32(bytes, 0), h = BitConverter.ToInt32(bytes, 4);
        var px = new int[w * h];
        Buffer.BlockCopy(bytes, 8, px, 0, px.Length * 4);
        return new PixelImage(w, h, px);
    }

    private static PixelImage Scene(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var img = new PixelImage(w, h);
        for (int i = 0; i < img.Px.Length; i++)
            img.Px[i] = unchecked((int)0xFF000000) | (rng.Next(256) << 16) | (rng.Next(256) << 8) | rng.Next(256);
        return img;
    }

    private static void Paste(PixelImage dst, PixelImage src, int ox, int oy, int shift = 0)
    {
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                int c = src.Px[y * src.Width + x];
                int r = Math.Min(255, Math.Max(0, ((c >> 16) & 0xFF) + shift));
                int g = Math.Min(255, Math.Max(0, ((c >> 8) & 0xFF) + shift));
                int b = Math.Min(255, Math.Max(0, (c & 0xFF) + shift));
                dst.Px[(oy + y) * dst.Width + ox + x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }
    }

    [Fact]
    public void Tolerant_FindsADarkenedIcon_ThatNormalMatchingMisses()
    {
        var icon = Icon();
        var t = new MatchTemplate(icon);
        var screen = Scene(1280, 720, 1);
        Paste(screen, icon, 400, 300, shift: -45);   // whole icon 45 levels darker
        Assert.False(ImageMatcher.Find(screen, t, 0.9).Found);
        var r = ImageMatcher.Find(screen, t, 0.9, tolerant: true);
        Assert.True(r.Found);
        Assert.Equal(400, r.X); Assert.Equal(300, r.Y);
    }

    [Fact]
    public void Tolerant_StillRejectsNoise()
    {
        var t = new MatchTemplate(Icon());
        Assert.False(ImageMatcher.Find(Scene(1280, 720, 2), t, 0.9, tolerant: true).Found);
    }

    [Fact]
    public void AnySize_FindsAnIconDrawn20PercentBigger()
    {
        var icon = Icon();
        var bigger = icon.Resize((int)Math.Round(icon.Width * 1.2), (int)Math.Round(icon.Height * 1.2));
        var screen = Scene(1280, 720, 3);
        Paste(screen, bigger, 700, 200);
        var normal = new[] { new MatchTemplate(icon) };
        Assert.False(ImageMatcher.FindAny(screen, normal, 0.9).Found);
        var sizes = new[] { new MatchTemplate(icon), new MatchTemplate(icon.Resize(bigger.Width, bigger.Height)) };
        var r = ImageMatcher.FindAny(screen, sizes, 0.9);
        Assert.True(r.Found);
        Assert.InRange(r.X, 699, 701);
        Assert.Equal(bigger.Width, r.Width);
    }

    [Fact]
    public void CropAndResult_AreInScreenCoordinates()
    {
        var icon = Icon();
        var screen = Scene(800, 600, 4);
        Paste(screen, icon, 500, 400);
        var part = screen.Crop(450, 350, 200, 200, null);
        var r = ImageMatcher.Find(part, new MatchTemplate(icon), 0.9);
        Assert.True(r.Found);
        Assert.Equal(50, r.X); Assert.Equal(50, r.Y);
        Assert.Equal(icon.Width, r.Width);
    }

    [Fact]
    public void SmallIcon_Factor1_FindsExactSpotAcrossReusedBuffers()
    {
        // 16x16 icon forces Factor == 1 (full-resolution scan path).
        var smallIcon = Icon().Resize(16, 16);
        var t = new MatchTemplate(smallIcon);
        var screenA = Scene(640, 480, 31);
        Paste(screenA, smallIcon, 412, 233);
        var screenB = Scene(800, 600, 32);
        Paste(screenB, smallIcon, 55, 490);

        var ra = ImageMatcher.Find(screenA, t, 0.95);
        Assert.True(ra.Found);
        Assert.Equal(412, ra.X);
        Assert.Equal(233, ra.Y);

        var rb = ImageMatcher.Find(screenB, t, 0.95);
        Assert.True(rb.Found);
        Assert.Equal(55, rb.X);
        Assert.Equal(490, rb.Y);
    }

    [Fact]
    public void FindAny_ReusesDownscaleAndSatAcrossSameFactorScales()
    {
        // 50x50 icon at 1.0 and 1.1 both produce Factor == 5; verify second scale matches cleanly.
        var baseIcon = Icon().Resize(50, 50);
        var scaled11 = baseIcon.Resize(55, 55);
        var screen = Scene(1000, 700, 41);
        Paste(screen, scaled11, 320, 180);

        var templates = new[] { new MatchTemplate(baseIcon), new MatchTemplate(scaled11) };
        var r = ImageMatcher.FindAny(screen, templates, 0.90);
        Assert.True(r.Found);
        Assert.InRange(r.X, 319, 321);
        Assert.InRange(r.Y, 179, 181);
        Assert.Equal(55, r.Width);
    }

    [Fact]
    public void WindowRelativeArea_FollowsMovedAndResizedWindow_AndRoundTripsSettings()
    {
        var m = new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x45 };
        // Pick box (1000, 800, 200, 120) inside a 4K game window on primary monitor (0, 0, 3840, 2160).
        m.SetAreaFromScreen(1000, 800, 200, 120, true, 0, 0, 3840, 2160);
        Assert.True(m.AreaRelative);
        Assert.Equal(1000, m.AreaX);
        Assert.Equal(800, m.AreaY);
        Assert.Equal(3840, m.AreaRefWidth);
        Assert.Equal(2160, m.AreaRefHeight);

        // Move game window to a left monitor at (-3840, 0) with same 4K size -> exact offset translation.
        int x, y, w, h;
        m.ResolveArea(-3840, 0, 7680, 2160, true, -3840, 0, 3840, 2160, out x, out y, out w, out h);
        Assert.Equal(-2840, x);
        Assert.Equal(800, y);
        Assert.Equal(200, w);
        Assert.Equal(120, h);

        // Resize game window to 1080p at (100, 50) -> proportional scaling.
        m.ResolveArea(0, 0, 3840, 2160, true, 100, 50, 1920, 1080, out x, out y, out w, out h);
        Assert.Equal(600, x);
        Assert.Equal(450, y);
        Assert.Equal(100, w);
        Assert.Equal(60, h);

        // No target window available -> falls back to full virtual screen.
        m.ResolveArea(0, 0, 3840, 2160, false, 0, 0, 0, 0, out x, out y, out w, out h);
        Assert.Equal(0, x); Assert.Equal(0, y); Assert.Equal(3840, w); Assert.Equal(2160, h);

        // Settings serialization round-trip preserves relative flag and reference size.
        var s = new AppSettings();
        s.AddMacro(m);
        var back = AppSettings.Parse(s.Serialize()).AllMacros[0];
        Assert.True(back.AreaRelative);
        Assert.Equal(1000, back.AreaX);
        Assert.Equal(800, back.AreaY);
        Assert.Equal(3840, back.AreaRefWidth);
        Assert.Equal(2160, back.AreaRefHeight);

        // Picking outside the target window stays fixed screen coordinates.
        m.SetAreaFromScreen(2500, 100, 200, 120, true, 0, 0, 1920, 1080);
        Assert.False(m.AreaRelative);
        Assert.Equal(0, m.AreaRefWidth);
    }
}
