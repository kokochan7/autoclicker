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
}
