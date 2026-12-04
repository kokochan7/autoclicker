using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace AutoClicker
{
    /// <summary>
    /// A captured bitmap read in place (no copy): the matcher shrinks it straight from the bitmap's memory and
    /// copies only the small patches it needs at full size. Dispose to unlock the bitmap.
    /// </summary>
    internal sealed unsafe class LockedBitmap : IPixelSource, IDisposable
    {
        private readonly Bitmap _bmp;
        private BitmapData _data;
        private readonly int* _scan;
        private readonly int _stride; // in pixels

        public int Width { get; }
        public int Height { get; }

        public LockedBitmap(Bitmap bmp)
        {
            _bmp = bmp;
            Width = bmp.Width;
            Height = bmp.Height;
            _data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            _scan = (int*)_data.Scan0;
            _stride = _data.Stride / 4;
        }

        public PixelImage Crop(int x, int y, int w, int h, int[] reuse)
        {
            var px = reuse != null && reuse.Length >= w * h ? reuse : new int[w * h];
            for (int row = 0; row < h; row++)
                Marshal.Copy((IntPtr)(_scan + (y + row) * _stride + x), px, row * w, w);
            return new PixelImage(w, h, px);
        }

        /// <summary>Same averaging as <see cref="PixelImage.Downscale(int, int[])"/>, read straight from the bitmap.</summary>
        public PixelImage Downscale(int f, int[] reuse)
        {
            if (f <= 1) return Crop(0, 0, Width, Height, reuse);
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
                    int* row = _scan + (y * f + yy) * _stride;
                    for (int x = 0; x < w; x++)
                    {
                        int* p = row + x * f;
                        int sa = 0, sr = 0, sg = 0, sb = 0;
                        for (int xx = 0; xx < f; xx += step)
                        {
                            int c = p[xx];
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

        public void Dispose()
        {
            if (_data == null) return;
            _bmp.UnlockBits(_data);
            _data = null;
        }
    }

    /// <summary>
    /// Screen capture with DXGI Desktop Duplication (Windows 8 and later). Much cheaper than GDI on big screens
    /// and sees more fullscreen games. Plain COM calls by vtable slot, so no extra libraries. Anything it can't
    /// handle (rotated screens, an area spanning two monitors, lost access) returns false, and the caller falls
    /// back to the normal GDI capture.
    /// </summary>
    internal sealed class DxgiCapture : IDisposable
    {
        private sealed class Output
        {
            public Rectangle Bounds;
            public IntPtr Device, Context, Dup, Staging;
            public int Width, Height;
            public bool HasFrame;
        }

        private readonly List<Output> _outputs = new List<Output>();
        private readonly List<IntPtr> _devices = new List<IntPtr>();
        private bool _ready;
        private long _retryAfterMs;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

        public string LastError { get; private set; }

        private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
        private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
        private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;

        private static Guid IID_IDXGIFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        private static Guid IID_IDXGIOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        private static Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        [StructLayout(LayoutKind.Sequential)]
        private struct TEXTURE2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MAPPED_SUBRESOURCE { public IntPtr pData; public uint RowPitch; public uint DepthPitch; }

        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint numLevels, uint sdk, out IntPtr device, out int level, out IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumFn(IntPtr self, uint index, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDescFn(IntPtr self, IntPtr desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateOutputFn(IntPtr self, IntPtr device, out IntPtr dup);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireNextFrameFn(IntPtr self, uint timeoutMs, IntPtr frameInfo, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseFrameFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture2DFn(IntPtr self, ref TEXTURE2D_DESC desc, IntPtr init, out IntPtr tex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceFn(IntPtr self, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapFn(IntPtr self, IntPtr resource, uint sub, int mapType, uint flags, out MAPPED_SUBRESOURCE mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapFn(IntPtr self, IntPtr resource, uint sub);

        private static T Slot<T>(IntPtr obj, int index) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(obj);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, index * IntPtr.Size), typeof(T));
        }

        private static void Release(IntPtr obj)
        {
            if (obj != IntPtr.Zero) Slot<ReleaseFn>(obj, 2)(obj);
        }

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException(what + " failed (0x" + hr.ToString("X8") + ")", hr);
        }

        private void Init()
        {
            IntPtr factory;
            Check(CreateDXGIFactory1(ref IID_IDXGIFactory1, out factory), "CreateDXGIFactory1");
            try
            {
                for (uint ai = 0; ; ai++)
                {
                    IntPtr adapter;
                    int hr = Slot<EnumFn>(factory, 12)(factory, ai, out adapter); // IDXGIFactory1::EnumAdapters1
                    if (hr == DXGI_ERROR_NOT_FOUND) break;
                    Check(hr, "EnumAdapters1");
                    try { AddAdapterOutputs(adapter); }
                    finally { Release(adapter); }
                }
            }
            finally { Release(factory); }
            if (_outputs.Count == 0) throw new InvalidOperationException("no screens could be duplicated");
            _ready = true;
        }

        private void AddAdapterOutputs(IntPtr adapter)
        {
            IntPtr device = IntPtr.Zero, context = IntPtr.Zero;
            var desc = Marshal.AllocHGlobal(256);
            try
            {
                for (uint oi = 0; ; oi++)
                {
                    IntPtr output;
                    int hr = Slot<EnumFn>(adapter, 7)(adapter, oi, out output); // IDXGIAdapter::EnumOutputs
                    if (hr == DXGI_ERROR_NOT_FOUND) break;
                    Check(hr, "EnumOutputs");
                    IntPtr output1 = IntPtr.Zero;
                    try
                    {
                        // DXGI_OUTPUT_DESC: WCHAR DeviceName[32]; RECT DesktopCoordinates; BOOL AttachedToDesktop; ...
                        Check(Slot<GetDescFn>(output, 7)(output, desc), "IDXGIOutput::GetDesc");
                        int left = Marshal.ReadInt32(desc, 64), top = Marshal.ReadInt32(desc, 68);
                        int right = Marshal.ReadInt32(desc, 72), bottom = Marshal.ReadInt32(desc, 76);
                        bool attached = Marshal.ReadInt32(desc, 80) != 0;
                        if (!attached) continue;

                        Check(Slot<QueryInterfaceFn>(output, 0)(output, ref IID_IDXGIOutput1, out output1), "QueryInterface(IDXGIOutput1)");
                        if (device == IntPtr.Zero)
                        {
                            int level;
                            // D3D_DRIVER_TYPE_UNKNOWN (0) with an explicit adapter; BGRA support flag; SDK version 7.
                            Check(D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out level, out context), "D3D11CreateDevice");
                            _devices.Add(device);
                            _devices.Add(context);
                        }
                        IntPtr dup;
                        Check(Slot<DuplicateOutputFn>(output1, 22)(output1, device, out dup), "DuplicateOutput");

                        // DXGI_OUTDUPL_DESC: DXGI_MODE_DESC (Width, Height, RefreshRate x2, Format, ScanlineOrdering, Scaling), Rotation, ...
                        Check(Slot<GetDescFn>(dup, 7)(dup, desc), "IDXGIOutputDuplication::GetDesc");
                        int w = Marshal.ReadInt32(desc, 0), h = Marshal.ReadInt32(desc, 4);
                        int rotation = Marshal.ReadInt32(desc, 28);
                        if (rotation > 1 || w != right - left || h != bottom - top) { Release(dup); continue; } // rotated or scaled: leave to GDI

                        var td = new TEXTURE2D_DESC
                        {
                            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                            SampleCount = 1, SampleQuality = 0, Usage = 3 /* STAGING */, BindFlags = 0, CPUAccessFlags = 0x20000 /* READ */, MiscFlags = 0,
                        };
                        IntPtr staging;
                        int thr = Slot<CreateTexture2DFn>(device, 5)(device, ref td, IntPtr.Zero, out staging);
                        if (thr < 0) { Release(dup); Check(thr, "CreateTexture2D"); }

                        _outputs.Add(new Output
                        {
                            Bounds = Rectangle.FromLTRB(left, top, right, bottom),
                            Device = device, Context = context, Dup = dup, Staging = staging, Width = w, Height = h,
                        });
                    }
                    finally
                    {
                        Release(output1);
                        Release(output);
                    }
                }
            }
            finally { Marshal.FreeHGlobal(desc); }
        }

        /// <summary>Copies <paramref name="area"/> of the screen into <paramref name="into"/> (same size). False = use GDI instead.</summary>
        public bool TryCapture(Rectangle area, Bitmap into)
        {
            if (!_ready)
            {
                if (_clock.ElapsedMilliseconds < _retryAfterMs) return false;
                try { Init(); LastError = null; }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    ReleaseAll();
                    _retryAfterMs = _clock.ElapsedMilliseconds + 10000; // don't hammer a setup that fails
                    return false;
                }
            }

            Output o = null;
            foreach (var x in _outputs) if (x.Bounds.Contains(area)) { o = x; break; }
            if (o == null) return false; // spans screens or not duplicable: GDI handles it

            try
            {
                IntPtr resource;
                var info = Marshal.AllocHGlobal(64); // DXGI_OUTDUPL_FRAME_INFO
                int hr;
                try { hr = Slot<AcquireNextFrameFn>(o.Dup, 8)(o.Dup, o.HasFrame ? 0u : 100u, info, out resource); }
                finally { Marshal.FreeHGlobal(info); }

                if (hr == DXGI_ERROR_ACCESS_LOST)
                {
                    // Resolution change, UAC prompt, fullscreen switch...: rebuild on a later call.
                    LastError = "screen access lost (display change); reconnecting";
                    ReleaseAll();
                    return false;
                }
                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                {
                    if (!o.HasFrame) return false; // nothing yet
                    // Nothing changed on screen: the staging copy still holds the latest picture.
                }
                else
                {
                    Check(hr, "AcquireNextFrame");
                    try
                    {
                        IntPtr tex;
                        Check(Slot<QueryInterfaceFn>(resource, 0)(resource, ref IID_ID3D11Texture2D, out tex), "QueryInterface(ID3D11Texture2D)");
                        Slot<CopyResourceFn>(o.Context, 47)(o.Context, o.Staging, tex); // ID3D11DeviceContext::CopyResource
                        Release(tex);
                        o.HasFrame = true;
                    }
                    finally
                    {
                        Release(resource);
                        Slot<ReleaseFrameFn>(o.Dup, 14)(o.Dup);
                    }
                }

                MAPPED_SUBRESOURCE map;
                Check(Slot<MapFn>(o.Context, 14)(o.Context, o.Staging, 0, 1 /* READ */, 0, out map), "Map");
                try
                {
                    var data = into.LockBits(new Rectangle(0, 0, area.Width, area.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int dx = area.X - o.Bounds.X, dy = area.Y - o.Bounds.Y;
                        var row = new byte[area.Width * 4];
                        for (int y = 0; y < area.Height; y++)
                        {
                            IntPtr src = IntPtr.Add(map.pData, (int)((dy + y) * map.RowPitch) + dx * 4);
                            Marshal.Copy(src, row, 0, row.Length);
                            Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
                        }
                    }
                    finally { into.UnlockBits(data); }
                }
                finally { Slot<UnmapFn>(o.Context, 15)(o.Context, o.Staging, 0); }
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                ReleaseAll();
                return false;
            }
        }

        private void ReleaseAll()
        {
            foreach (var o in _outputs) { Release(o.Staging); Release(o.Dup); }
            _outputs.Clear();
            foreach (var d in _devices) Release(d);
            _devices.Clear();
            _ready = false;
        }

        public void Dispose() => ReleaseAll();
    }
}
