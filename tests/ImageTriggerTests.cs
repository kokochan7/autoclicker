using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using AutoClicker;
using Xunit;
using Xunit.Abstractions;

public class ImageTriggerTests
{
    private readonly ITestOutputHelper _log;
    public ImageTriggerTests(ITestOutputHelper log) { _log = log; }

    /// <summary>The snowflake-shield icon from the request, stored as raw ARGB so tests need no image library.</summary>
    private static PixelImage LoadIcon()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "assets", "snowflake-icon.bin"));
        int w = BitConverter.ToInt32(bytes, 0), h = BitConverter.ToInt32(bytes, 4);
        var px = new int[w * h];
        Buffer.BlockCopy(bytes, 8, px, 0, px.Length * 4);
        return new PixelImage(w, h, px);
    }

    /// <summary>A busy fake game screen: gradients, blocks of colour and noise, including blues and teals like the icon.</summary>
    private static PixelImage Scene(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var img = new PixelImage(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int r = (x * 255 / w + rng.Next(30)) & 0xFF;
                int g = (y * 255 / h + rng.Next(30)) & 0xFF;
                int b = ((x + y) * 128 / (w + h) + 90 + rng.Next(30)) & 0xFF;
                img.Px[y * w + x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }
        for (int i = 0; i < 300; i++)
        {
            int bw = rng.Next(20, 160), bh = rng.Next(20, 160);
            int color = unchecked((int)0xFF000000) | (rng.Next(40, 140) << 16) | (rng.Next(120, 230) << 8) | rng.Next(150, 255);
            img.Fill(rng.Next(w), rng.Next(h), bw, bh, color);
        }
        return img;
    }

    private static void Paste(PixelImage dst, PixelImage src, int ox, int oy, int noise = 0, int shift = 0, int seed = 1)
    {
        var rng = new Random(seed);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                int c = src.Px[y * src.Width + x];
                int r = Clamp(((c >> 16) & 0xFF) + shift + (noise > 0 ? rng.Next(-noise, noise + 1) : 0));
                int g = Clamp(((c >> 8) & 0xFF) + shift + (noise > 0 ? rng.Next(-noise, noise + 1) : 0));
                int b = Clamp((c & 0xFF) + shift + (noise > 0 ? rng.Next(-noise, noise + 1) : 0));
                dst.Px[(oy + y) * dst.Width + ox + x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }
    }

    private static PixelImage Rotate90(PixelImage s)
    {
        var d = new PixelImage(s.Height, s.Width);
        for (int y = 0; y < s.Height; y++)
            for (int x = 0; x < s.Width; x++)
                d.Px[x * d.Width + (s.Height - 1 - y)] = s.Px[y * s.Width + x];
        return d;
    }

    private static int Clamp(int v) => v < 0 ? 0 : (v > 255 ? 255 : v);

    [Fact]
    public void FindsTheIcon_AtTheExactSpot()
    {
        var icon = LoadIcon();
        var t = new MatchTemplate(icon);
        var screen = Scene(1920, 1080, 7);
        Paste(screen, icon, 1337, 611);
        var r = ImageMatcher.Find(screen, t, 0.90);
        _log.WriteLine($"exact: ({r.X},{r.Y}) score {r.Score:F3}");
        Assert.True(r.Found);
        Assert.Equal(1337, r.X);
        Assert.Equal(611, r.Y);
        Assert.True(r.Score > 0.99);
    }

    [Fact]
    public void FindsTheIcon_WithNoiseAndABrightnessShift()
    {
        // Game effects, compression and lighting never give a pixel-perfect copy.
        var icon = LoadIcon();
        var t = new MatchTemplate(icon);
        var screen = Scene(1920, 1080, 8);
        Paste(screen, icon, 200, 900, noise: 15, shift: 10);
        var r = ImageMatcher.Find(screen, t, 0.90);
        _log.WriteLine($"noisy: ({r.X},{r.Y}) score {r.Score:F3}");
        Assert.True(r.Found);
        Assert.InRange(r.X, 199, 201);
        Assert.InRange(r.Y, 899, 901);
    }

    [Fact]
    public void DoesNotFire_WhenTheIconIsNotThere()
    {
        var icon = LoadIcon();
        var t = new MatchTemplate(icon);
        var screen = Scene(1920, 1080, 9);
        // A look-alike: the same tile turned sideways has the same colours and border, but isn't the icon.
        var crop = new PixelImage(85, 85);
        for (int y = 0; y < 85; y++) for (int x = 0; x < 85; x++) crop.Px[y * 85 + x] = icon.Px[y * icon.Width + x];
        Paste(screen, Rotate90(crop), 500, 500);
        var r = ImageMatcher.Find(screen, t, 0.90);
        _log.WriteLine($"absent: score {r.Score:F3}");
        Assert.False(r.Found);
    }

    [Fact]
    public void FullScreen4K_IsFastEnough()
    {
        var icon = LoadIcon();
        var t = new MatchTemplate(icon);
        var screen = Scene(3840, 2160, 10);
        Paste(screen, icon, 3000, 1800, noise: 8);
        ImageMatcher.Find(screen, t, 0.90); // warm up
        var sw = Stopwatch.StartNew();
        const int runs = 5;
        MatchResult r = default;
        for (int i = 0; i < runs; i++) r = ImageMatcher.Find(screen, t, 0.90);
        double ms = sw.Elapsed.TotalMilliseconds / runs;
        _log.WriteLine($"4K search: {ms:F1} ms per check, score {r.Score:F3}");
        Assert.True(r.Found);
        Assert.True(ms < 400, "a 4K check took " + ms + " ms");
    }

    [Fact]
    public void TransparentPixels_AreIgnored()
    {
        var icon = LoadIcon();
        // Cut out the corners: whatever is behind them on screen must not matter.
        var cut = new PixelImage(icon.Width, icon.Height, (int[])icon.Px.Clone());
        for (int y = 0; y < 20; y++) for (int x = 0; x < 20; x++) cut.Px[y * cut.Width + x] = 0;
        var t = new MatchTemplate(cut);
        var screen = Scene(800, 600, 11);
        Paste(screen, icon, 100, 100);
        screen.Fill(100, 100, 20, 20, unchecked((int)0xFFFF00FF));
        var r = ImageMatcher.Find(screen, t, 0.95);
        Assert.True(r.Found);
        Assert.Equal(100, r.X);
    }

    [Fact]
    public void ReusedBuffers_GiveTheSameAnswer_AcrossScreenSizes()
    {
        // Buffers are reused between checks; switching between areas of different sizes must not leave stale data.
        var icon = LoadIcon();
        var t = new MatchTemplate(icon);
        var big = Scene(1920, 1080, 21); Paste(big, icon, 900, 400);
        var small = Scene(500, 300, 22); Paste(small, icon, 37, 101);
        var empty = Scene(1200, 700, 23);
        for (int round = 0; round < 3; round++)
        {
            var a = ImageMatcher.Find(big, t, 0.9);
            Assert.True(a.Found); Assert.Equal(900, a.X); Assert.Equal(400, a.Y);
            var b = ImageMatcher.Find(small, t, 0.9);
            Assert.True(b.Found); Assert.Equal(37, b.X); Assert.Equal(101, b.Y);
            Assert.False(ImageMatcher.Find(empty, t, 0.9).Found);
        }
    }

    [Fact]
    public void LongRun_ManyAppearances_EachPressedOnce()
    {
        // Simulates a long session: the icon comes and goes 200 times, sometimes flickering.
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetMacros(new[] { new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x45, Mode = PlaybackMode.PlayOnce, DelayMs = 1, HoldMs = 0 } });
        var r = e.Runners[0];
        var p = new ImagePresence();
        int fired = 0;
        for (int i = 0; i < 200; i++)
        {
            foreach (bool seen in new[] { true, true, false, true, true, false, false, false })
            {
                int change = p.Update(seen);
                if (change > 0) { while (!e.FireImage(r)) Thread.Sleep(1); fired++; }
                else if (change < 0) e.SetImageVisible(r, false);
            }
        }
        e.WaitAllIdle(2000);
        Assert.Equal(200, fired);
        Assert.Equal(200, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void FireImage_SaysWhenItCouldNotStart()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetMacros(new[] { new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x45, Mode = PlaybackMode.PlayOnce, DelayMs = 300, HoldMs = 5 } });
        var r = e.Runners[0];
        Assert.True(e.FireImage(r));
        Assert.False(e.FireImage(r)); // still waiting out the 300 ms gap: caller retries instead of losing it
        e.WaitAllIdle(2000);
        Assert.True(e.FireImage(r));
        e.WaitAllIdle(2000);
        Assert.Equal(2, o.Presses);
        e.On = false;
        Assert.False(e.FireImage(r));
    }

    [Fact]
    public void Settings_KeepRepressTime()
    {
        var s = new AppSettings();
        s.Macros.Add(new Macro { Name = "m", Source = TriggerSource.Image, ImagePath = "a.png", OutputKey = 0x45, RepressMs = 1500 });
        Assert.Equal(1500, AppSettings.Parse(s.Serialize()).Macros[0].RepressMs);
        Assert.Equal(0, AppSettings.Parse("[macro]\nname=a\n").Macros[0].RepressMs);
        Assert.Equal(100, AppSettings.Parse("[macro]\nrepress_ms=5\n").Macros[0].RepressMs);
    }

    [Fact]
    public void Presence_FiresOncePerAppearance()
    {
        var p = new ImagePresence();
        Assert.Equal(1, p.Update(true));   // appears: fire
        Assert.Equal(0, p.Update(true));   // still there: nothing
        Assert.Equal(0, p.Update(false));  // one missed check (flicker): still counts as there
        Assert.Equal(0, p.Update(true));
        Assert.Equal(0, p.Update(false));
        Assert.Equal(-1, p.Update(false)); // gone for two checks in a row
        Assert.Equal(0, p.Update(false));
        Assert.Equal(1, p.Update(true));   // back again: fire again
    }

    [Fact]
    public void Presence_IsMoreForgivingOnceSeen()
    {
        var p = new ImagePresence();
        Assert.Equal(0.9, p.Threshold(0.9), 3);
        p.Update(true);
        Assert.True(p.Threshold(0.9) < 0.9);
    }

    [Fact]
    public void Engine_PlayOnceImageMacro_PressesOncePerAppearance()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetMacros(new[] { new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = 0x45, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 5 } });
        var r = e.Runners[0];

        e.SetImageVisible(r, true);
        e.SetImageVisible(r, true); // reported again while still showing
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);

        e.SetImageVisible(r, false);
        e.SetImageVisible(r, true);
        e.WaitAllIdle(2000);
        Assert.Equal(2, o.Presses);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void Engine_ImageMacro_IgnoresKeysAndRespectsMasterSwitch()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o);
        e.SetMacros(new[] { new Macro { Name = "icon", Source = TriggerSource.Image, ImagePath = "x.png", TriggerKey = 0x75, OutputKey = 0x45, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 5 } });
        Assert.False(e.HandleInput(0x75, true)); // an image macro never reacts to its old trigger key
        e.HandleInput(0x75, false);
        e.On = false;
        e.SetImageVisible(e.Runners[0], true);
        e.WaitAllIdle(2000);
        Assert.Equal(0, o.Presses);
    }

    [Fact]
    public void Settings_RoundTripImageFields()
    {
        var s = new AppSettings();
        s.Macros.Add(new Macro
        {
            Name = "icon", Source = TriggerSource.Image, ImagePath = @"C:\Users\me\AppData\Roaming\Curad\images\image-1.png",
            OutputKey = 0x45, MatchPercent = 87, ScanMs = 250, AreaX = -1920, AreaY = 10, AreaWidth = 400, AreaHeight = 300,
        });
        var back = AppSettings.Parse(s.Serialize()).Macros[0];
        Assert.Equal(TriggerSource.Image, back.Source);
        Assert.Equal(s.Macros[0].ImagePath, back.ImagePath);
        Assert.Equal(87, back.MatchPercent);
        Assert.Equal(250, back.ScanMs);
        Assert.Equal(-1920, back.AreaX);
        Assert.Equal(400, back.AreaWidth);
        Assert.True(back.IsComplete);
    }

    [Fact]
    public void OldSettingsFiles_StillLoadAsKeyMacros()
    {
        var m = AppSettings.Parse("[macro]\nname=a\ntrigger=117\noutput=69\nmatch_percent=5\nscan_ms=1\n").Macros[0];
        Assert.Equal(TriggerSource.Key, m.Source);
        Assert.Equal(Macro.MinMatchPercent, m.MatchPercent);
        Assert.Equal(Macro.MinScanMs, m.ScanMs);
        Assert.True(m.IsComplete);
    }
}

public class AppFilterTests
{
    private const int Trigger = 0x75, Out = 0x45;

    [Fact]
    public void SameApp_IgnoresCaseFoldersAndExe()
    {
        Assert.True(Macro.SameApp("Game.EXE", "game.exe"));
        Assert.True(Macro.SameApp(@"C:\Games\Foo\game.exe", "game"));
        Assert.False(Macro.SameApp("game.exe", "notepad.exe"));
        Assert.False(Macro.SameApp(null, "game.exe"));
    }

    [Fact]
    public void KeyTrigger_OnlyFiresInItsApp_AndPassesThroughElsewhere()
    {
        string front = "notepad.exe";
        var o = new FakeOutput();
        var e = new MacroEngine(o, () => front);
        e.SetMacros(new[] { new Macro { Name = "m", TriggerKey = Trigger, OutputKey = Out, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 5, AppName = "game.exe" } });

        Assert.False(e.HandleInput(Trigger, true));  // other app: not blocked, nothing plays
        Assert.False(e.HandleInput(Trigger, false));
        e.WaitAllIdle(2000);
        Assert.Equal(0, o.Presses);

        front = "GAME.exe";
        Assert.True(e.HandleInput(Trigger, true));   // its app: blocked and plays
        e.HandleInput(Trigger, false);
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void NoApp_MeansWholePc()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o, () => "anything.exe");
        e.SetMacros(new[] { new Macro { Name = "m", TriggerKey = Trigger, OutputKey = Out, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 5 } });
        e.HandleInput(Trigger, true); e.HandleInput(Trigger, false);
        e.WaitAllIdle(2000);
        Assert.Equal(1, o.Presses);
    }

    [Fact]
    public void Toggle_PausesWhileAnotherAppIsInFront()
    {
        string front = "game.exe";
        var o = new FakeOutput();
        var e = new MacroEngine(o, () => front);
        e.SetMacros(new[] { new Macro { Name = "m", TriggerKey = Trigger, OutputKey = Out, Mode = PlaybackMode.Toggle, DelayMs = 20, HoldMs = 2, AppName = "game.exe" } });
        e.HandleInput(Trigger, true); e.HandleInput(Trigger, false);
        Thread.Sleep(150);
        front = "discord.exe";
        Thread.Sleep(60); // let a press in flight finish
        int before = o.Presses;
        Thread.Sleep(200);
        Assert.Equal(before, o.Presses);     // nothing typed into the other app
        front = "game.exe";
        Thread.Sleep(150);
        Assert.True(o.Presses > before);     // carries on when back
        e.StopAll(); e.WaitAllIdle(2000);
        Assert.True(o.AllReleased);
    }

    [Fact]
    public void ImageTrigger_IgnoredWhenAppNotInFront()
    {
        var o = new FakeOutput();
        var e = new MacroEngine(o, () => "notepad.exe");
        e.SetMacros(new[] { new Macro { Name = "m", Source = TriggerSource.Image, ImagePath = "x.png", OutputKey = Out, Mode = PlaybackMode.PlayOnce, DelayMs = 20, HoldMs = 5, AppName = "game.exe" } });
        e.SetImageVisible(e.Runners[0], true);
        e.WaitAllIdle(2000);
        Assert.Equal(0, o.Presses);
    }

    [Fact]
    public void Settings_KeepTheApp()
    {
        var s = new AppSettings();
        s.Macros.Add(new Macro { Name = "m", AppName = "Game.exe", TriggerKey = Trigger, OutputKey = Out });
        Assert.Equal("Game.exe", AppSettings.Parse(s.Serialize()).Macros[0].AppName);
        Assert.Equal("", AppSettings.Parse("[macro]\nname=a\n").Macros[0].AppName);
    }
}
