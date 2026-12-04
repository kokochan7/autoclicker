using System;
using System.Collections.Generic;

namespace AutoClicker
{
    /// <summary>A plain block of 32-bit pixels (0xAARRGGBB), so matching works without System.Drawing.</summary>
    public sealed class PixelImage
    {
        public readonly int Width;
        public readonly int Height;
        public readonly int[] Px;

        public PixelImage(int width, int height, int[] px = null)
        {
            if (width <= 0 || height <= 0) throw new ArgumentException("Image must not be empty.");
            Width = width;
            Height = height;
            Px = px ?? new int[width * height];
            if (Px.Length < width * height) throw new ArgumentException("Pixel buffer is too small.");
        }

        /// <summary>
        /// Shrinks by a whole factor, averaging each f×f block (alpha included). For bigger blocks only every
        /// other pixel is read, which is four times less work and looks the same at this size.
        /// </summary>
        public PixelImage Downscale(int f) => Downscale(f, null);

        /// <summary>Same, but writes into <paramref name="reuse"/> when it is big enough, so repeated checks don't allocate.</summary>
        public PixelImage Downscale(int f, int[] reuse)
        {
            if (f <= 1) return this;
            int w = Width / f, h = Height / f;
            if (w < 1 || h < 1) return null;
            int step = f >= 4 ? 2 : 1;
            int per = (f + step - 1) / step;
            int n = per * per;
            var outPx = reuse != null && reuse.Length >= w * h ? reuse : new int[w * h];
            var a = new int[w]; var r = new int[w]; var g = new int[w]; var b = new int[w];
            for (int y = 0; y < h; y++)
            {
                Array.Clear(a, 0, w); Array.Clear(r, 0, w); Array.Clear(g, 0, w); Array.Clear(b, 0, w);
                for (int yy = 0; yy < f; yy += step)
                {
                    int row = (y * f + yy) * Width;
                    for (int x = 0; x < w; x++)
                    {
                        int p = row + x * f;
                        int sa = 0, sr = 0, sg = 0, sb = 0;
                        for (int xx = 0; xx < f; xx += step)
                        {
                            int c = Px[p + xx];
                            sa += (c >> 24) & 0xFF; sr += (c >> 16) & 0xFF; sg += (c >> 8) & 0xFF; sb += c & 0xFF;
                        }
                        a[x] += sa; r[x] += sr; g[x] += sg; b[x] += sb;
                    }
                }
                int o = y * w;
                for (int x = 0; x < w; x++)
                    outPx[o + x] = ((a[x] / n) << 24) | ((r[x] / n) << 16) | ((g[x] / n) << 8) | (b[x] / n);
            }
            return new PixelImage(w, h, outPx);
        }

        /// <summary>Paints a rectangle one flat colour (used to blank out the app's own window).</summary>
        public void Fill(int x0, int y0, int w, int h, int color)
        {
            int x1 = Math.Min(Width, x0 + w), y1 = Math.Min(Height, y0 + h);
            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++) Px[y * Width + x] = color;
        }
    }

    public struct MatchResult
    {
        /// <summary>True when the best spot scored at or above the requested match.</summary>
        public bool Found;
        /// <summary>Top-left corner of the best spot, in the searched image's pixels.</summary>
        public int X, Y;
        /// <summary>0..1, where 1 is a pixel-perfect match. Negative when nothing came close.</summary>
        public double Score;
    }

    /// <summary>
    /// A reference image prepared for fast searching. Transparent pixels (alpha under 128) are ignored,
    /// so a PNG with a cut-out background matches whatever is behind the icon.
    /// </summary>
    public sealed class MatchTemplate
    {
        /// <summary>The coarse search works on images shrunk so the template is about this many pixels across.</summary>
        private const int CoarseSize = 10;

        public readonly int Width, Height;
        internal readonly int Factor;
        internal readonly Points Full;
        internal readonly Points Coarse;
        internal readonly int CoarseWidth, CoarseHeight;

        internal sealed class Points
        {
            public int[] Dx, Dy, R, G, B;
            public int Count => Dx.Length;

            // A grid of fully opaque cells with the template's total red, green and blue in each. Used for a
            // cheap lower bound on the difference, so most spots are rejected without touching their pixels.
            // Cells come in levels (1×1, 2×2, 4×4); each level on its own is a valid bound, and the cheap ones go first.
            public int[] CellX0, CellY0, CellX1, CellY1, CellR, CellG, CellB;
            public int[] LevelEnd;
        }

        public MatchTemplate(PixelImage img)
        {
            Width = img.Width;
            Height = img.Height;
            Full = Collect(img);
            if (Full.Count < 16) throw new ArgumentException("The image is too small or almost fully transparent.");

            Factor = Math.Max(1, Math.Min(img.Width, img.Height) / CoarseSize);
            if (Factor > 1)
            {
                var small = img.Downscale(Factor);
                CoarseWidth = small.Width;
                CoarseHeight = small.Height;
                Coarse = Collect(small);
                if (Coarse.Count < 9) { Factor = 1; Coarse = Full; CoarseWidth = Width; CoarseHeight = Height; }
            }
            else
            {
                Coarse = Full;
                CoarseWidth = Width;
                CoarseHeight = Height;
            }
        }

        private static Points Collect(PixelImage img)
        {
            var list = new List<int>();
            for (int i = 0; i < img.Width * img.Height; i++)
                if (((img.Px[i] >> 24) & 0xFF) >= 128) list.Add(i);

            // Shuffle with a fixed seed: checking pixels in a scattered order lets a bad spot be rejected
            // after a handful of pixels instead of scanning the template row by row.
            var rng = new Random(12345);
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                int t = list[i]; list[i] = list[j]; list[j] = t;
            }

            var p = new Points
            {
                Dx = new int[list.Count], Dy = new int[list.Count],
                R = new int[list.Count], G = new int[list.Count], B = new int[list.Count],
            };
            BuildCells(img, p);
            for (int k = 0; k < list.Count; k++)
            {
                int i = list[k], c = img.Px[i];
                p.Dx[k] = i % img.Width;
                p.Dy[k] = i / img.Width;
                p.R[k] = (c >> 16) & 0xFF;
                p.G[k] = (c >> 8) & 0xFF;
                p.B[k] = c & 0xFF;
            }
            return p;
        }

        private static readonly int[] GridLevels = { 1, 2, 4 };

        private static void BuildCells(PixelImage img, Points p)
        {
            var x0 = new List<int>(); var y0 = new List<int>(); var x1 = new List<int>(); var y1 = new List<int>();
            var sr = new List<int>(); var sg = new List<int>(); var sb = new List<int>();
            var levelEnd = new List<int>();
            foreach (int grid in GridLevels)
            {
                int gx = Math.Min(grid, img.Width), gy = Math.Min(grid, img.Height);
                for (int cy = 0; cy < gy; cy++)
                    for (int cx = 0; cx < gx; cx++)
                    {
                        int ax = cx * img.Width / gx, bx = (cx + 1) * img.Width / gx;
                        int ay = cy * img.Height / gy, by = (cy + 1) * img.Height / gy;
                        int tr = 0, tg = 0, tb = 0;
                        bool opaque = true;
                        for (int y = ay; y < by && opaque; y++)
                            for (int x = ax; x < bx; x++)
                            {
                                int c = img.Px[y * img.Width + x];
                                if (((c >> 24) & 0xFF) < 128) { opaque = false; break; }
                                tr += (c >> 16) & 0xFF; tg += (c >> 8) & 0xFF; tb += c & 0xFF;
                            }
                        if (!opaque || bx <= ax || by <= ay) continue; // cells with see-through pixels can't give a safe bound
                        x0.Add(ax); y0.Add(ay); x1.Add(bx); y1.Add(by); sr.Add(tr); sg.Add(tg); sb.Add(tb);
                    }
                levelEnd.Add(x0.Count);
            }
            p.LevelEnd = levelEnd.ToArray();
            p.CellX0 = x0.ToArray(); p.CellY0 = y0.ToArray(); p.CellX1 = x1.ToArray(); p.CellY1 = y1.ToArray();
            p.CellR = sr.ToArray(); p.CellG = sg.ToArray(); p.CellB = sb.ToArray();
        }
    }

    /// <summary>
    /// Finds a template inside a larger image. Score is 1 minus the average colour difference, so 0.9 means
    /// the pixels are on average within 10% of the reference. Two passes keep it light: a coarse pass over
    /// shrunken images finds candidate spots, then a full-resolution pass checks only around those.
    /// </summary>
    public static class ImageMatcher
    {
        private const int MaxCandidates = 6;

        public static MatchResult Find(PixelImage screen, MatchTemplate t, double minScore)
        {
            var none = new MatchResult { Score = -1 };
            if (screen == null || t == null || screen.Width < t.Width || screen.Height < t.Height) return none;

            // The coarse pass is blurrier and can be off by part of a block, so it is more forgiving.
            double coarseMin = Math.Max(0.5, minScore - 0.12);
            var candidates = new List<(int x, int y, double s)>();

            if (t.Factor > 1)
            {
                // Reuse this thread's buffer: a 4K screen shrinks to a few hundred KB, checked several times a second.
                var small = screen.Downscale(t.Factor, _smallBuffer);
                if (small != null) _smallBuffer = small.Px;
                if (small == null || small.Width < t.CoarseWidth || small.Height < t.CoarseHeight) return none;
                Scan(small, t.Coarse, t.CoarseWidth, t.CoarseHeight, coarseMin, candidates);
            }
            else
            {
                Scan(screen, t.Full, t.Width, t.Height, coarseMin, candidates);
            }
            if (candidates.Count == 0) return none;

            var best = none;
            int f = t.Factor;
            // The template's pixels are already in random order, so the first few hundred are a fair sample.
            int sample = Math.Min(t.Full.Count, Math.Max(64, t.Full.Count / 8));
            foreach (var c in candidates)
            {
                // Step 1: find the best spot near the candidate using the sample only.
                int cx = c.x * f, cy = c.y * f;
                int x0 = Math.Max(0, cx - f), x1 = Math.Min(screen.Width - t.Width, cx + f);
                int y0 = Math.Max(0, cy - f), y1 = Math.Min(screen.Height - t.Height, cy + f);
                int bx = -1, by = -1;
                double bs = -1;
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        double s = ScoreAt(screen, t.Full, x, y, Math.Max(coarseMin - 0.05, bs), sample);
                        if (s > bs) { bs = s; bx = x; by = y; }
                    }
                if (bx < 0) continue;

                // Step 2: score that spot and its neighbours with every pixel.
                for (int y = Math.Max(0, by - 1); y <= Math.Min(screen.Height - t.Height, by + 1); y++)
                    for (int x = Math.Max(0, bx - 1); x <= Math.Min(screen.Width - t.Width, bx + 1); x++)
                    {
                        double s = ScoreAt(screen, t.Full, x, y, Math.Max(coarseMin, best.Score));
                        if (s > best.Score) best = new MatchResult { X = x, Y = y, Score = s };
                    }
            }
            best.Found = best.Score >= minScore;
            return best;
        }

        /// <summary>Score at one spot, or -1 as soon as it is certain to be below <paramref name="floor"/>.</summary>
        internal static double ScoreAt(PixelImage img, MatchTemplate.Points p, int x, int y, double floor, int count = -1)
        {
            int n = count < 0 ? p.Count : count;
            long limit = (long)Math.Floor((1 - floor) * 765.0 * n);
            long sum = 0;
            int stride = img.Width;
            int baseIdx = y * stride + x;
            var px = img.Px;
            for (int k = 0; k < n; k++)
            {
                int c = px[baseIdx + p.Dy[k] * stride + p.Dx[k]];
                int dr = ((c >> 16) & 0xFF) - p.R[k];
                int dg = ((c >> 8) & 0xFF) - p.G[k];
                int db = (c & 0xFF) - p.B[k];
                sum += (dr < 0 ? -dr : dr) + (dg < 0 ? -dg : dg) + (db < 0 ? -db : db);
                if (sum > limit) return -1;
            }
            return 1.0 - sum / (765.0 * n);
        }

        /// <summary>Summed-area tables of one colour channel each: any rectangle's total in four lookups.</summary>
        [ThreadStatic] private static int[] _smallBuffer;
        [ThreadStatic] private static int[] _satR, _satG, _satB;

        private static int[] Reuse(ref int[] buf, int size)
        {
            if (buf == null || buf.Length < size) buf = new int[size];
            return buf;
        }

        private static void SumTables(PixelImage img, out int[] tr, out int[] tg, out int[] tb)
        {
            int w = img.Width, h = img.Height, sw = w + 1;
            int size = sw * (h + 1);
            tr = Reuse(ref _satR, size); tg = Reuse(ref _satG, size); tb = Reuse(ref _satB, size);
            // Buffers are reused, so the zero top row and left column have to be written every time.
            Array.Clear(tr, 0, sw); Array.Clear(tg, 0, sw); Array.Clear(tb, 0, sw);
            for (int y = 1; y <= h; y++) { tr[y * sw] = 0; tg[y * sw] = 0; tb[y * sw] = 0; }
            for (int y = 0; y < h; y++)
            {
                int rr = 0, rg = 0, rb = 0, src = y * w, dst = (y + 1) * sw + 1, up = y * sw + 1;
                for (int x = 0; x < w; x++)
                {
                    int c = img.Px[src + x];
                    rr += (c >> 16) & 0xFF; rg += (c >> 8) & 0xFF; rb += c & 0xFF;
                    tr[dst + x] = tr[up + x] + rr;
                    tg[dst + x] = tg[up + x] + rg;
                    tb[dst + x] = tb[up + x] + rb;
                }
            }
        }

        private static int Abs(int v) => v < 0 ? -v : v;

        private static void Scan(PixelImage img, MatchTemplate.Points p, int tw, int th, double min, List<(int x, int y, double s)> keep)
        {
            int maxX = img.Width - tw, maxY = img.Height - th;
            int[] satR, satG, satB;
            SumTables(img, out satR, out satG, out satB);
            int sw = img.Width + 1;
            int cells = p.CellR.Length;
            // Cell corners as offsets into the tables, relative to the spot being tested.
            var a = new int[cells]; var b = new int[cells]; var c = new int[cells]; var d = new int[cells];
            for (int i = 0; i < cells; i++)
            {
                a[i] = p.CellY0[i] * sw + p.CellX0[i];
                b[i] = p.CellY0[i] * sw + p.CellX1[i];
                c[i] = p.CellY1[i] * sw + p.CellX0[i];
                d[i] = p.CellY1[i] * sw + p.CellX1[i];
            }
            int n = p.Count;
            for (int y = 0; y <= maxY; y++)
                for (int x = 0; x <= maxX; x++)
                {
                    double floor = min;
                    // Once the list is full, a spot has to beat the weakest candidate to matter.
                    if (keep.Count == MaxCandidates) floor = Math.Max(floor, keep[keep.Count - 1].s);
                    long limit = (long)Math.Floor((1 - floor) * 765.0 * n);

                    // Over a block of pixels, the summed difference is at least the difference of the sums,
                    // so this never rejects a spot that the full check would accept.
                    int o = y * sw + x;
                    long bound = 0;
                    for (int lv = 0, i = 0; lv < p.LevelEnd.Length && bound <= limit; lv++)
                    {
                        bound = 0;
                        for (int end = p.LevelEnd[lv]; i < end; i++)
                        {
                            int oa = o + a[i], ob = o + b[i], oc = o + c[i], od = o + d[i];
                            bound += Abs(satR[od] - satR[ob] - satR[oc] + satR[oa] - p.CellR[i])
                                   + Abs(satG[od] - satG[ob] - satG[oc] + satG[oa] - p.CellG[i])
                                   + Abs(satB[od] - satB[ob] - satB[oc] + satB[oa] - p.CellB[i]);
                        }
                    }
                    if (bound > limit) continue;

                    double s = ScoreAt(img, p, x, y, floor);
                    if (s < 0) continue;
                    Insert(keep, x, y, s, Math.Max(2, Math.Min(tw, th) / 2));
                }
        }

        /// <summary>Keeps the best few spots, sorted best first, and never two spots right next to each other.</summary>
        private static void Insert(List<(int x, int y, double s)> keep, int x, int y, double s, int near)
        {
            for (int i = 0; i < keep.Count; i++)
            {
                var k = keep[i];
                if (Math.Abs(k.x - x) <= near && Math.Abs(k.y - y) <= near)
                {
                    if (s <= k.s) return;
                    keep.RemoveAt(i);
                    break;
                }
            }
            int at = 0;
            while (at < keep.Count && keep[at].s >= s) at++;
            keep.Insert(at, (x, y, s));
            if (keep.Count > MaxCandidates) keep.RemoveAt(keep.Count - 1);
        }
    }

    /// <summary>
    /// Turns a stream of match scores into "appeared" / "went away" events, so one appearance of the icon
    /// fires once even if the score wobbles. Once seen, the score may dip a little (hysteresis) before it
    /// counts as gone, and it has to be missing on <see cref="MissesToClear"/> checks in a row.
    /// </summary>
    public sealed class ImagePresence
    {
        public const double Hysteresis = 0.02;
        public const int MissesToClear = 2;

        private int _misses;
        public bool Visible { get; private set; }

        /// <summary>The score needed on the next check: a bit lower while the icon is already showing.</summary>
        public double Threshold(double minScore) => Visible ? Math.Max(0, minScore - Hysteresis) : minScore;

        /// <summary>Feeds one check. Returns +1 when the icon appeared, -1 when it went away, 0 for no change.</summary>
        public int Update(bool seen)
        {
            if (seen)
            {
                _misses = 0;
                if (Visible) return 0;
                Visible = true;
                return 1;
            }
            if (!Visible) return 0;
            if (++_misses < MissesToClear) return 0;
            Visible = false;
            _misses = 0;
            return -1;
        }

        public void Reset() { Visible = false; _misses = 0; }
    }
}
