using System.Runtime.InteropServices;

namespace PtzPlus.Ndi;

/// <summary>A camera's picture: NDI for real, a simulation in the self-test.</summary>
public interface IPicture : IDisposable
{
    long Count { get; }
    bool Live { get; }
    string? Error { get; }
    (byte[] bgr, int w, int h, long n)? Latest();
}

/// <summary>
/// Watches one camera's NDI feed at the lowest bandwidth NDI offers and keeps a small copy of the latest frame (256 wide, BGR),
/// enough to measure and to show a preview. Frames are freed as soon as they're copied.
/// </summary>
public sealed class NdiPicture : IPicture
{
    public const int W = 256;
    [DllImport("Processing.NDI.Lib.x64.dll")] static extern void NDIlib_recv_free_video_v2(IntPtr p, IntPtr video);

    public string Source { get; }
    readonly Thread _thread;
    volatile bool _run = true;
    readonly object _gate = new();
    byte[]? _frame; int _h; long _count; DateTime _at;
    public string? Error { get; private set; }

    public NdiPicture(string source)
    {
        Source = source;
        _thread = new Thread(Loop) { IsBackground = true, Name = "NDI " + source };
        _thread.Start();
    }

    /// <summary>Frames received so far; the matcher waits for this to move on after a change.</summary>
    public long Count { get { lock (_gate) return _count; } }
    public bool Live { get { lock (_gate) return _frame != null && (DateTime.UtcNow - _at).TotalSeconds < 2; } }

    public (byte[] bgr, int w, int h, long n)? Latest()
    {
        lock (_gate) return _frame == null ? null : ((byte[])_frame.Clone(), W, _h, _count);
    }

    unsafe void Loop()
    {
        if (!NdiLib.Initialize(out var err)) { Error = err; return; }
        IntPtr name = Marshal.StringToCoTaskMemUTF8(Source);
        var c = new NdiRecvCreateV3 { source_to_connect_to = new NdiSource { p_ndi_name = name }, color_format = 0 /*BGRX*/, bandwidth = 0 /*lowest*/, allow_video_fields = 0 };
        IntPtr recv = NdiLib.NDIlib_recv_create_v3(ref c);
        IntPtr vf = Marshal.AllocHGlobal(Marshal.SizeOf<NdiVideoFrameV2>());
        try
        {
            if (recv == IntPtr.Zero) { Error = "couldn't open the NDI feed"; return; }
            while (_run)
            {
                var af = new NdiAudioFrameV2();
                int type = NdiLib.NDIlib_recv_capture_v2(recv, vf, ref af, IntPtr.Zero, 500);
                if (type == 2) { NdiLib.NDIlib_recv_free_audio_v2(recv, ref af); continue; }
                if (type != 1) continue;
                var f = Marshal.PtrToStructure<NdiVideoFrameV2>(vf);
                try
                {
                    if (f.xres <= 0 || f.yres <= 0 || f.p_data == IntPtr.Zero) continue;
                    int h = Math.Max(1, f.yres * W / f.xres);
                    var small = Shrink((byte*)f.p_data, f.xres, f.yres, f.line_stride_in_bytes, h);
                    lock (_gate) { _frame = small; _h = h; _count++; _at = DateTime.UtcNow; }
                    Error = null;
                }
                finally { NDIlib_recv_free_video_v2(recv, vf); }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(vf);
            if (recv != IntPtr.Zero) NdiLib.NDIlib_recv_destroy(recv);
            Marshal.FreeCoTaskMem(name);
        }
    }

    /// <summary>Box-averages a BGRX frame down to W x h BGR.</summary>
    public static unsafe byte[] Shrink(byte* src, int sw, int sh, int stride, int h)
    {
        var dst = new byte[W * h * 3];
        for (int y = 0; y < h; y++)
        {
            int y0 = y * sh / h, y1 = Math.Max(y0 + 1, (y + 1) * sh / h);
            for (int x = 0; x < W; x++)
            {
                int x0 = x * sw / W, x1 = Math.Max(x0 + 1, (x + 1) * sw / W);
                int b = 0, g = 0, r = 0, n = 0;
                for (int yy = y0; yy < y1; yy += 2)   // every other row/column is plenty for an average
                for (int xx = x0; xx < x1; xx += 2)
                {
                    byte* p = src + yy * stride + xx * 4;
                    b += p[0]; g += p[1]; r += p[2]; n++;
                }
                int o = (y * W + x) * 3;
                dst[o] = (byte)(b / n); dst[o + 1] = (byte)(g / n); dst[o + 2] = (byte)(r / n);
            }
        }
        return dst;
    }

    /// <summary>The frame as a .bmp file, for the page's preview (no image library needed, safe on any thread).</summary>
    public static byte[] Bmp(byte[] bgr, int w, int h)
    {
        int row = (w * 3 + 3) & ~3, size = 54 + row * h;
        var o = new byte[size];
        void I32(int at, int v) => BitConverter.GetBytes(v).CopyTo(o, at);
        o[0] = (byte)'B'; o[1] = (byte)'M'; I32(2, size); I32(10, 54); I32(14, 40); I32(18, w); I32(22, h);
        o[26] = 1; o[28] = 24; I32(34, row * h);
        for (int y = 0; y < h; y++) Buffer.BlockCopy(bgr, (h - 1 - y) * w * 3, o, 54 + y * row, w * 3);
        return o;
    }

    public void Dispose() { _run = false; _thread.Join(1500); }
}
