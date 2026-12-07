using System;
using System.Collections.Generic;

namespace AutoClicker
{
    /// <summary>
    /// Something the matcher can search: a plain pixel array, or (in the app) a captured bitmap read in place,
    /// so a 4K frame doesn't have to be copied before it is shrunk.
    /// </summary>
    public interface IPixelSource
    {
        int Width { get; }
        int Height { get; }
        /// <summary>Shrunk by a whole factor (see <see cref="PixelImage.Downscale(int, int[])"/>), reusing the buffer if it fits.</summary>
        PixelImage Downscale(int f, int[] reuse);
        /// <summary>A copy of one rectangle, reusing the buffer if it fits.</summary>
        PixelImage Crop(int x, int y, int w, int h, int[] reuse);
    }

    /// <summary>A plain block of 32-bit pixels (0xAARRGGBB), so matching works without System.Drawing.</summary>
    public sealed unsafe class PixelImage : IPixelSource
    {
        [ThreadStatic] private static int[] _dsA, _dsR, _dsG, _dsB;

        public int Width { get; }
        public int Height { get; }
        public readonly int[] Px;

        public PixelImage Crop(int x, int y, int w, int h, int[] reuse)
        {
            var px = reuse != null && reuse.Length >= w * h ? reuse : new int[w * h];
            for (int row = 0; row < h; row++) Array.Copy(Px, (y + row) * Width + x, px, row * w, w);
            return new PixelImage(w, h, px);
        }

        /// <summary>Resized with bilinear filtering (alpha included), for looking at other sizes.</summary>
        public PixelImage Resize(int w, int h)
        {
            var o = new PixelImage(w, h);
            for (int y = 0; y < h; y++)
            {
                double sy = Math.Max(0, (y + 0.5) * Height / h - 0.5);
                int y0 = Math.Min(Height - 1, (int)sy), y1 = Math.Min(Height - 1, y0 + 1);
                double fy = sy - y0;
                for (int x = 0; x < w; x++)
                {
                    double sx = Math.Max(0, (x + 0.5) * Width / w - 0.5);
                    int x0 = Math.Min(Width - 1, (int)sx), x1 = Math.Min(Width - 1, x0 + 1);
                    double fx = sx - x0;
                    int c00 = Px[y0 * Width + x0], c10 = Px[y0 * Width + x1], c01 = Px[y1 * Width + x0], c11 = Px[y1 * Width + x1];
                    int result = 0;
                    for (int shift = 0; shift < 32; shift += 8)
                    {
                        double top = ((c00 >> shift) & 0xFF) * (1 - fx) + ((c10 >> shift) & 0xFF) * fx;
                        double bottom = ((c01 >> shift) & 0xFF) * (1 - fx) + ((c11 >> shift) & 0xFF) * fx;
                        int v = (int)Math.Round(top * (1 - fy) + bottom * fy);
                        result |= (v & 0xFF) << shift;
                    }
                    o.Px[y * w + x] = result;
                }
            }
            return o;
        }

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

        private static int[] EnsureRow(ref int[] buf, int w)
        {
            if (buf == null || buf.Length < w) buf = new int[w];
            return buf;
        }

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
            var a = EnsureRow(ref _dsA, w);
            var r = EnsureRow(ref _dsR, w);
            var g = EnsureRow(ref _dsG, w);
            var b = EnsureRow(ref _dsB, w);
            int width = Width;
            fixed (int* pSrc = Px, pOut = outPx, pA = a, pR = r, pG = g, pB = b)
            {
                for (int y = 0; y < h; y++)
                {
                    Array.Clear(a, 0, w); Array.Clear(r, 0, w); Array.Clear(g, 0, w); Array.Clear(b, 0, w);
                    for (int yy = 0; yy < f; yy += step)
                    {
                        int* row = pSrc + (y * f + yy) * width;
                        for (int x = 0; x < w; x++)
                        {
                            int* p = row + x * f;
                            int sa = 0, sr = 0, sg = 0, sb = 0;
                            for (int xx = 0; xx < f; xx += step)
                            {
                                int c = p[xx];
                                sa += (c >> 24) & 0xFF; sr += (c >> 16) & 0xFF; sg += (c >> 8) & 0xFF; sb += c & 0xFF;
                            }
                            pA[x] += sa; pR[x] += sr; pG[x] += sg; pB[x] += sb;
                        }
                    }
                    int* dst = pOut + y * w;
                    for (int x = 0; x < w; x++)
                        dst[x] = ((pA[x] / n) << 24) | ((pR[x] / n) << 16) | ((pG[x] / n) << 8) | (pB[x] / n);
                }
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
        /// <summary>Size of the matched picture (differs from the original when other sizes are searched).</summary>
        public int Width, Height;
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

        internal struct SamplePoint
        {
            public int Dx, Dy;
            public byte R, G, B;
        }

        internal sealed class Points
        {
            public SamplePoint[] Items;
            public int Count => Items.Length;

            // A grid of fully opaque cells with the template's total red, green and blue in each. Used for a
            // cheap lower bound on the difference, so most spots are rejected without touching their pixels.
            // Cells come in levels (1×1, 2×2, 4×4); each level on its own is a valid bound, and the cheap ones go first.
            public int[] CellX0, CellY0, CellX1, CellY1, CellR, CellG, CellB, CellN;
            /// <summary>True when cell 0 covers the whole template (no see-through pixels).</summary>
            public bool WholeCell;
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

            var items = new SamplePoint[list.Count];
            for (int k = 0; k < list.Count; k++)
            {
                int i = list[k], c = img.Px[i];
                items[k] = new SamplePoint
                {
                    Dx = i % img.Width,
                    Dy = i / img.Width,
                    R = (byte)((c >> 16) & 0xFF),
                    G = (byte)((c >> 8) & 0xFF),
                    B = (byte)(c & 0xFF),
                };
            }

            var p = new Points { Items = items };
            BuildCells(img, p);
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
            p.CellN = new int[p.CellR.Length];
            for (int i = 0; i < p.CellN.Length; i++) p.CellN[i] = (p.CellX1[i] - p.CellX0[i]) * (p.CellY1[i] - p.CellY0[i]);
            p.WholeCell = p.LevelEnd.Length > 0 && p.LevelEnd[0] == 1;
        }
    }

    /// <summary>
    /// Finds a template inside a larger image. Score is 1 minus the average colour difference, so 0.9 means
    /// the pixels are on average within 10% of the reference. Two passes keep it light: a coarse pass over
    /// shrunken images finds candidate spots, then a full-resolution pass checks only around those.
    /// </summary>
    public static unsafe class ImageMatcher
    {
        private const int MaxCandidates = 6;

        /// <summary>Biggest overall brightness change that tolerant matching will ignore, per colour channel.</summary>
        public const int MaxShift = 96;

        public static MatchResult Find(IPixelSource screen, MatchTemplate t, double minScore, bool tolerant = false)
        {
            PixelImage cachedImg = null;
            int cachedFactor = 0;
            bool satReady = false;
            return FindCore(screen, t, minScore, tolerant, ref cachedImg, ref cachedFactor, ref satReady);
        }

        /// <summary>
        /// Tries each template (for example the picture at several sizes) and returns the first that matches,
        /// else the best score seen. Consecutive templates with the same downscale factor reuse both the
        /// shrunk frame and its summed-area tables.
        /// </summary>
        public static MatchResult FindAny(IPixelSource screen, IList<MatchTemplate> templates, double minScore, bool tolerant = false)
        {
            var best = new MatchResult { Score = -1 };
            PixelImage cachedImg = null;
            int cachedFactor = 0;
            bool satReady = false;
            for (int i = 0; i < templates.Count; i++)
            {
                var r = FindCore(screen, templates[i], minScore, tolerant, ref cachedImg, ref cachedFactor, ref satReady);
                if (r.Found) return r;
                if (r.Score > best.Score) best = r;
            }
            return best;
        }

        private static MatchResult FindCore(IPixelSource screen, MatchTemplate t, double minScore, bool tolerant,
            ref PixelImage cachedImg, ref int cachedFactor, ref bool satReady)
        {
            var none = new MatchResult { Score = -1 };
            if (screen == null || t == null || screen.Width < t.Width || screen.Height < t.Height) return none;

            // The coarse pass is blurrier and can be off by part of a block, so it is more forgiving.
            double coarseMin = Math.Max(0.5, minScore - 0.12);
            var candidates = _candidates ?? (_candidates = new List<(int x, int y, double s)>(MaxCandidates + 1));
            candidates.Clear();

            int f = t.Factor;
            if (f > 1)
            {
                PixelImage small;
                if (cachedFactor == f && cachedImg != null)
                {
                    small = cachedImg;
                }
                else
                {
                    // Reuse this thread's buffer: a 4K screen shrinks to a few hundred KB, checked several times a second.
                    small = screen.Downscale(f, _smallBuffer);
                    if (small != null) _smallBuffer = small.Px;
                    cachedImg = small;
                    cachedFactor = f;
                    satReady = false;
                }
                if (small == null || small.Width < t.CoarseWidth || small.Height < t.CoarseHeight) return none;
                Scan(small, t.Coarse, t.CoarseWidth, t.CoarseHeight, coarseMin, candidates, tolerant, ref satReady);
            }
            else
            {
                PixelImage whole;
                if (cachedFactor == 1 && cachedImg != null)
                {
                    whole = cachedImg;
                }
                else
                {
                    whole = screen as PixelImage ?? screen.Crop(0, 0, screen.Width, screen.Height, _smallBuffer);
                    if (!ReferenceEquals(whole, screen)) _smallBuffer = whole.Px;
                    cachedImg = whole;
                    cachedFactor = 1;
                    satReady = false;
                }
                Scan(whole, t.Full, t.Width, t.Height, coarseMin, candidates, tolerant, ref satReady);
                if (candidates.Count == 0) return none;
                // Factor == 1 already scored at full resolution; candidates[0] is the global maximum.
                var top = candidates[0];
                return new MatchResult
                {
                    Found = top.s >= minScore,
                    X = top.x,
                    Y = top.y,
                    Width = t.Width,
                    Height = t.Height,
                    Score = top.s,
                };
            }
            if (candidates.Count == 0) return none;

            var best = none;
            // The template's pixels are already in random order, so the first few hundred are a fair sample.
            int sample = Math.Min(t.Full.Count, Math.Max(64, t.Full.Count / 8));
            for (int ci = 0; ci < candidates.Count; ci++)
            {
                var c = candidates[ci];
                // Only the pixels around this candidate are needed at full resolution: copy just that patch.
                int cx = c.x * f, cy = c.y * f;
                int x0 = Math.Max(0, cx - f - 1), x1 = Math.Min(screen.Width - t.Width, cx + f + 1);
                int y0 = Math.Max(0, cy - f - 1), y1 = Math.Min(screen.Height - t.Height, cy + f + 1);
                if (x1 < x0 || y1 < y0) continue;
                var patch = screen.Crop(x0, y0, x1 - x0 + t.Width, y1 - y0 + t.Height, _patchBuffer);
                _patchBuffer = patch.Px;

                // Step 1: find the best spot near the candidate using the sample only.
                int bx = -1, by = -1;
                double bs = -1;
                int maxPy = patch.Height - t.Height, maxPx = patch.Width - t.Width;
                for (int y = 0; y <= maxPy; y++)
                    for (int x = 0; x <= maxPx; x++)
                    {
                        double s = ScoreAt(patch, t.Full, x, y, Math.Max(coarseMin - 0.05, bs), sample, tolerant);
                        if (s > bs) { bs = s; bx = x; by = y; }
                    }
                if (bx < 0) continue;

                // Step 2: score that spot and its neighbours with every pixel.
                int ny0 = Math.Max(0, by - 1), ny1 = Math.Min(maxPy, by + 1);
                int nx0 = Math.Max(0, bx - 1), nx1 = Math.Min(maxPx, bx + 1);
                for (int y = ny0; y <= ny1; y++)
                    for (int x = nx0; x <= nx1; x++)
                    {
                        double s = ScoreAt(patch, t.Full, x, y, Math.Max(coarseMin, best.Score), -1, tolerant);
                        if (s > best.Score) best = new MatchResult { X = x0 + x, Y = y0 + y, Score = s, Width = t.Width, Height = t.Height };
                    }
            }
            best.Found = best.Score >= minScore;
            return best;
        }

        /// <summary>
        /// Score at one spot, or -1 as soon as it is certain to be below <paramref name="floor"/>. Tolerant: the
        /// average colour difference over the sample is subtracted first, so a brighter or darker icon still matches.
        /// </summary>
        internal static double ScoreAt(PixelImage img, MatchTemplate.Points p, int x, int y, double floor, int count = -1, bool tolerant = false)
        {
            return ScoreAtCore(img, p, x, y, floor, count, tolerant, false, 0, 0, 0);
        }

        private static double ScoreAtCore(PixelImage img, MatchTemplate.Points p, int x, int y, double floor, int count,
            bool tolerant, bool hasOffset, int offR, int offG, int offB)
        {
            int n = count < 0 ? p.Count : count;
            int stride = img.Width;
            int baseIdx = y * stride + x;
            long limit = (long)Math.Floor((1 - floor) * 765.0 * n);
            fixed (int* pPxAll = img.Px)
            fixed (MatchTemplate.SamplePoint* pts = p.Items)
            {
                int* pBase = pPxAll + baseIdx;
                if (tolerant && !hasOffset)
                {
                    int m = Math.Min(n, Math.Max(32, n / 4));
                    long sr = 0, sg = 0, sb = 0;
                    for (int k = 0; k < m; k++)
                    {
                        MatchTemplate.SamplePoint sp = pts[k];
                        int c = pBase[sp.Dy * stride + sp.Dx];
                        sr += ((c >> 16) & 0xFF) - sp.R;
                        sg += ((c >> 8) & 0xFF) - sp.G;
                        sb += (c & 0xFF) - sp.B;
                    }
                    offR = ClampShift((int)(sr / m));
                    offG = ClampShift((int)(sg / m));
                    offB = ClampShift((int)(sb / m));
                }

                long sum = 0;
                for (int k = 0; k < n; k++)
                {
                    MatchTemplate.SamplePoint sp = pts[k];
                    int c = pBase[sp.Dy * stride + sp.Dx];
                    int dr = ((c >> 16) & 0xFF) - sp.R - offR;
                    int dg = ((c >> 8) & 0xFF) - sp.G - offG;
                    int db = (c & 0xFF) - sp.B - offB;
                    sum += (dr < 0 ? -dr : dr) + (dg < 0 ? -dg : dg) + (db < 0 ? -db : db);
                    if (sum > limit) return -1;
                }
                return 1.0 - sum / (765.0 * n);
            }
        }

        private static int ClampShift(int v) => v < -MaxShift ? -MaxShift : (v > MaxShift ? MaxShift : v);

        /// <summary>Summed-area tables of one colour channel each: any rectangle's total in four lookups.</summary>
        [ThreadStatic] private static int[] _smallBuffer, _patchBuffer;
        [ThreadStatic] private static int[] _satR, _satG, _satB;
        [ThreadStatic] private static List<(int x, int y, double s)> _candidates;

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
            fixed (int* pPx = img.Px, pR = tr, pG = tg, pB = tb)
            {
                for (int y = 0; y < h; y++)
                {
                    int rowDst = (y + 1) * sw;
                    pR[rowDst] = 0; pG[rowDst] = 0; pB[rowDst] = 0;
                    int rr = 0, rg = 0, rb = 0;
                    int* src = pPx + y * w;
                    int* dstR = pR + rowDst + 1, upR = pR + y * sw + 1;
                    int* dstG = pG + rowDst + 1, upG = pG + y * sw + 1;
                    int* dstB = pB + rowDst + 1, upB = pB + y * sw + 1;
                    for (int x = 0; x < w; x++)
                    {
                        int c = src[x];
                        rr += (c >> 16) & 0xFF;
                        rg += (c >> 8) & 0xFF;
                        rb += c & 0xFF;
                        dstR[x] = upR[x] + rr;
                        dstG[x] = upG[x] + rg;
                        dstB[x] = upB[x] + rb;
                    }
                }
            }
        }

        private static int Abs(int v) => v < 0 ? -v : v;

        private static void Scan(PixelImage img, MatchTemplate.Points p, int tw, int th, double min,
            List<(int x, int y, double s)> keep, bool tolerant, ref bool satReady)
        {
            int maxX = img.Width - tw, maxY = img.Height - th;
            int[] satR, satG, satB;
            if (satReady)
            {
                satR = _satR; satG = _satG; satB = _satB;
            }
            else
            {
                SumTables(img, out satR, out satG, out satB);
                satReady = true;
            }
            int sw = img.Width + 1;
            int cells = p.CellR.Length;
            int* a = stackalloc int[cells];
            int* b = stackalloc int[cells];
            int* c = stackalloc int[cells];
            int* d = stackalloc int[cells];
            for (int i = 0; i < cells; i++)
            {
                a[i] = p.CellY0[i] * sw + p.CellX0[i];
                b[i] = p.CellY0[i] * sw + p.CellX1[i];
                c[i] = p.CellY1[i] * sw + p.CellX0[i];
                d[i] = p.CellY1[i] * sw + p.CellX1[i];
            }
            int n = p.Count;
            int near = Math.Max(2, Math.Min(tw, th) / 2);
            double floor = min;
            long limit = (long)Math.Floor((1 - floor) * 765.0 * n);
            bool wholeCell = p.WholeCell;
            bool useBound = !tolerant || wholeCell;
            int levels = p.LevelEnd.Length;

            fixed (int* pSatR = satR, pSatG = satG, pSatB = satB,
                        pCellR = p.CellR, pCellG = p.CellG, pCellB = p.CellB, pCellN = p.CellN, pLevelEnd = p.LevelEnd)
            {
                int n0 = wholeCell ? pCellN[0] : 1;
                int a0 = wholeCell ? a[0] : 0, b0 = wholeCell ? b[0] : 0, c0 = wholeCell ? c[0] : 0, d0 = wholeCell ? d[0] : 0;
                int cr0 = wholeCell ? pCellR[0] : 0, cg0 = wholeCell ? pCellG[0] : 0, cb0 = wholeCell ? pCellB[0] : 0;

                for (int y = 0; y <= maxY; y++)
                {
                    int rowO = y * sw;
                    for (int x = 0; x <= maxX; x++)
                    {
                        // Over a block of pixels, the summed difference is at least the difference of the sums,
                        // so this never rejects a spot that the full check would accept.
                        int o = rowO + x;
                        int offR = 0, offG = 0, offB = 0;
                        if (tolerant && wholeCell)
                        {
                            offR = ClampShift((pSatR[o + d0] - pSatR[o + b0] - pSatR[o + c0] + pSatR[o + a0] - cr0) / n0);
                            offG = ClampShift((pSatG[o + d0] - pSatG[o + b0] - pSatG[o + c0] + pSatG[o + a0] - cg0) / n0);
                            offB = ClampShift((pSatB[o + d0] - pSatB[o + b0] - pSatB[o + c0] + pSatB[o + a0] - cb0) / n0);
                        }
                        if (useBound)
                        {
                            long bound = 0;
                            for (int lv = 0, i = 0; lv < levels && bound <= limit; lv++)
                            {
                                bound = 0;
                                int end = pLevelEnd[lv];
                                for (; i < end; i++)
                                {
                                    int oa = o + a[i], ob = o + b[i], oc = o + c[i], od = o + d[i], cn = pCellN[i];
                                    bound += Abs(pSatR[od] - pSatR[ob] - pSatR[oc] + pSatR[oa] - pCellR[i] - cn * offR)
                                           + Abs(pSatG[od] - pSatG[ob] - pSatG[oc] + pSatG[oa] - pCellG[i] - cn * offG)
                                           + Abs(pSatB[od] - pSatB[ob] - pSatB[oc] + pSatB[oa] - pCellB[i] - cn * offB);
                                    if (bound > limit) break;
                                }
                            }
                            if (bound > limit) continue;
                        }

                        double s = ScoreAtCore(img, p, x, y, floor, -1, tolerant, tolerant && wholeCell, offR, offG, offB);
                        if (s < 0) continue;
                        Insert(keep, x, y, s, near);
                        if (keep.Count == MaxCandidates)
                        {
                            double nextFloor = Math.Max(min, keep[MaxCandidates - 1].s);
                            if (nextFloor > floor)
                            {
                                floor = nextFloor;
                                limit = (long)Math.Floor((1 - floor) * 765.0 * n);
                            }
                        }
                    }
                }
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
