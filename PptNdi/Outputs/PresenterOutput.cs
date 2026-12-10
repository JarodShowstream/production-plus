using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PptNdi.Ndi;
using PptNdi.Ppt;

namespace PptNdi.Outputs;

/// <summary>
/// "Presenter view": one 1920x1080 NDI feed with the current slide (live, so animations play), the next slide and the notes,
/// in boxes placed with the layout editor. The still parts (labels, next slide, notes, slide number, clock) are drawn only
/// when they change; each new slide frame is scaled straight into its box from the slide feed. Nothing runs while no PC
/// receives this feed.
/// </summary>
public sealed unsafe class PresenterOutput : IDisposable
{
    public const int W = 1920, H = 1080;
    private readonly RenderThread _rt;
    private readonly NdiVideoPump _pump;
    private readonly NdiVideoPump? _slidePump;
    private readonly OffscreenSurface _base;
    private readonly byte[] _frame = GC.AllocateArray<byte>(W * H * 4, pinned: true);
    private readonly object _gate = new();
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly int _frameMs;
    private volatile bool _run = true, _baseDirty = true;
    private long _lastV = -1;
    private int _lastMinute = -1;

    // what is shown (under _gate)
    private Settings _s;
    private string? _nextPath; private bool _nextEnd;
    private NotesDoc _notes = NotesDoc.Empty;
    private int _slideNo, _count;
    private double _scroll;
    private BitmapImage? _nextImg; private string? _nextImgPath;

    public int Connections => _pump.Sender.Connections;
    public string Info { get; private set; } = "Idle";

    public PresenterOutput(Settings s, RenderThread rt, NdiVideoPump? slidePump)
    {
        _s = s; _rt = rt; _slidePump = slidePump;
        var (n, d) = Settings.ParseFps(s.SlideFps);
        _frameMs = (int)Math.Max(15, 1000.0 * d / n);
        _pump = new NdiVideoPump(s.PresenterName, n, d, W, H);
        _base = rt.Dispatcher.Invoke(() => new OffscreenSurface(W, H));
        _thread = new Thread(Loop) { IsBackground = true, Name = "Presenter view" };
        _thread.Start();
    }

    public void SetLayout(Settings s) { lock (_gate) _s = s; Dirty(); }
    public void SetNext(NextSlideInfo n) { lock (_gate) { _nextPath = n.ImagePath; _nextEnd = n.IsEnd; } Dirty(); }
    public void SetNotes(NotesDoc doc, int slide, int count) { lock (_gate) { _notes = doc; _slideNo = slide; _count = count; } Dirty(); }
    public void SetScroll(double fraction) { lock (_gate) { if (Math.Abs(fraction - _scroll) < 0.002) return; _scroll = fraction; } Dirty(); }
    private void Dirty() { _baseDirty = true; _wake.Set(); }

    private void Loop()
    {
        while (_run)
        {
            if (_pump.Sender.RawConnections == 0) { _lastV = -1; _baseDirty = true; _wake.WaitOne(250); continue; }
            try
            {
                int minute = DateTime.Now.Minute;
                if (minute != _lastMinute) { _lastMinute = minute; _baseDirty = true; }   // the clock shows minutes
                bool draw = false;
                if (_baseDirty) { _baseDirty = false; _rt.Dispatcher.Invoke(DrawBase); draw = true; }
                long v = _slidePump?.Version ?? 0;
                if (v != _lastV) { _lastV = v; draw = true; }
                if (draw)
                {
                    Compose();
                    fixed (byte* p = _frame) _pump.Publish((IntPtr)p, W, H, W * 4);
                    Info = "Sending";
                }
            }
            catch (Exception ex) { Info = "Error: " + ex.Message; Thread.Sleep(500); }
            _wake.WaitOne(_frameMs);   // at most the slide feed's frame rate
        }
    }

    private static Int32Rect Box(double[] b) => new((int)Math.Round(b[0]), (int)Math.Round(b[1]), (int)Math.Round(b[2]), (int)Math.Round(b[3]));

    /// <summary>Where a w x h picture sits inside a box, letterboxed and centred.</summary>
    public static Int32Rect Fit(Int32Rect box, int w, int h)
    {
        if (w <= 0 || h <= 0 || box.Width <= 0 || box.Height <= 0) return new Int32Rect(box.X, box.Y, 0, 0);
        double sc = Math.Min((double)box.Width / w, (double)box.Height / h);
        int fw = Math.Max(1, (int)(w * sc)), fh = Math.Max(1, (int)(h * sc));
        return new Int32Rect(box.X + (box.Width - fw) / 2, box.Y + (box.Height - fh) / 2, fw, fh);
    }

    private void Compose()
    {
        fixed (byte* dst = _frame) fixed (byte* src = _base.Buffer) Buffer.MemoryCopy(src, dst, _frame.Length, _frame.Length);
        if (_slidePump == null) return;
        Int32Rect box; lock (_gate) box = Box(_s.PresenterCurrent);
        // copy the frame out first: the slide feed's lock is held only for one memcpy, so its 30 fps never waits on the scaling
        int w = 0, h = 0;
        _slidePump.Peek((p, pw, ph) =>
        {
            w = pw; h = ph; long n = (long)pw * ph * 4;
            if (_slideCopy.Length < n) _slideCopy = GC.AllocateArray<byte>((int)n, pinned: true);
            fixed (byte* d = _slideCopy) Buffer.MemoryCopy((void*)p, d, n, n);
        });
        var r = Clip(Fit(box, w, h));
        if (r.Width <= 0 || r.Height <= 0) return;
        fixed (byte* src = _slideCopy) fixed (byte* dst = _frame) Scale(src, w, h, w * 4, dst, W * 4, r);
    }
    private byte[] _slideCopy = Array.Empty<byte>();

    private static Int32Rect Clip(Int32Rect r)
    {
        int x0 = Math.Max(0, r.X), y0 = Math.Max(0, r.Y), x1 = Math.Min(W, r.X + r.Width), y1 = Math.Min(H, r.Y + r.Height);
        return x1 <= x0 || y1 <= y0 ? new Int32Rect(0, 0, 0, 0) : new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>Bilinear scale of a BGRA picture into dst at r (whole picture, already fitted and clipped). Rows run in parallel.</summary>
    public static void Scale(byte* src, int sw, int sh, int sstride, byte* dst, int dstride, Int32Rect r)
    {
        long xstep = ((long)sw << 16) / r.Width, ystep = ((long)sh << 16) / r.Height;
        nint s = (nint)src, d0 = (nint)dst;
        Parallel.For(0, r.Height, y =>
        {
            byte* srcp = (byte*)s;
            long sy = y * ystep + (ystep >> 1) - 32768; if (sy < 0) sy = 0;
            int y0 = Math.Min((int)(sy >> 16), sh - 1), fy = (int)((sy & 0xFFFF) >> 8), y1 = Math.Min(y0 + 1, sh - 1);
            byte* r0 = srcp + (long)y0 * sstride, r1 = srcp + (long)y1 * sstride;
            byte* d = (byte*)d0 + (long)(r.Y + y) * dstride + (long)r.X * 4;
            long sx = (xstep >> 1) - 32768;
            for (int x = 0; x < r.Width; x++, sx += xstep, d += 4)
            {
                long cx = sx < 0 ? 0 : sx;
                int x0 = Math.Min((int)(cx >> 16), sw - 1), fx = (int)((cx & 0xFFFF) >> 8), x1 = Math.Min(x0 + 1, sw - 1);
                byte* a = r0 + x0 * 4, b = r0 + x1 * 4, c = r1 + x0 * 4, e = r1 + x1 * 4;
                int ifx = 256 - fx, ify = 256 - fy;
                d[0] = (byte)(((a[0] * ifx + b[0] * fx) * ify + (c[0] * ifx + e[0] * fx) * fy) >> 16);
                d[1] = (byte)(((a[1] * ifx + b[1] * fx) * ify + (c[1] * ifx + e[1] * fx) * fy) >> 16);
                d[2] = (byte)(((a[2] * ifx + b[2] * fx) * ify + (c[2] * ifx + e[2] * fx) * fy) >> 16);
                d[3] = 255;
            }
        });
    }

    // ------------------------------------------------------------ the still layer (render thread)
    private static readonly Brush Back = Frozen(Color.FromRgb(0x0B, 0x0B, 0x0E)), Panel = Frozen(Color.FromRgb(0x17, 0x17, 0x1C)),
        Label = Frozen(Color.FromRgb(0xE8, 0xEA, 0xEE)), Dim = Frozen(Color.FromRgb(0x8A, 0x8F, 0x98)), CurAccent = Frozen(Color.FromRgb(0xF2, 0x30, 0x6F)), NextAccent = Frozen(Color.FromRgb(0x3B, 0x9B, 0xFF));
    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private void DrawBase()
    {
        Settings s; string? nextPath; bool nextEnd; NotesDoc notes; int slide, count; double scroll;
        lock (_gate) { s = _s; nextPath = _nextPath; nextEnd = _nextEnd; notes = _notes; slide = _slideNo; count = _count; scroll = _scroll; }
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Back, null, new Rect(0, 0, W, H));
            if (count > 0) dc.DrawText(OffscreenSurface.Text($"Slide {slide} / {count}", 30, Dim, weight: FontWeights.SemiBold), new Point(40, 30));
            var clock = OffscreenSurface.Text(DateTime.Now.ToString("h:mm tt"), 30, Dim, weight: FontWeights.SemiBold);
            dc.DrawText(clock, new Point(W - 40 - clock.Width, 30));

            var cur = Box(s.PresenterCurrent); var next = Box(s.PresenterNext); var nb = Box(s.PresenterNotes);
            Labelled(dc, cur, "CURRENT", CurAccent);
            Labelled(dc, next, "NEXT", NextAccent);
            Labelled(dc, nb, "NOTES", Dim);
            if (_slidePump == null) Centered(dc, cur, "The slide feed is off");

            // next slide
            if (nextPath != null && File.Exists(nextPath))
            {
                if (_nextImgPath != nextPath)
                {
                    var bmp = new BitmapImage();
                    using (var fs = File.OpenRead(nextPath)) { bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = fs; bmp.EndInit(); }
                    bmp.Freeze(); _nextImg = bmp; _nextImgPath = nextPath;
                }
                var f = Fit(next, _nextImg!.PixelWidth, _nextImg.PixelHeight);
                dc.DrawImage(_nextImg, new Rect(f.X, f.Y, f.Width, f.Height));
            }
            else Centered(dc, next, nextEnd ? "End of slide show" : "—");

            // notes, following the Notes feed's scroll position
            string text = string.Join("\n", notes.Paragraphs.Select(p => (p.Bullet != null ? "•  " : "") + NotesDoc.TextOf(p)));
            if (text.Trim().Length == 0) Centered(dc, nb, count > 0 ? "No notes on this slide" : "");
            else
            {
                const double pad = 22;
                var ft = OffscreenSurface.Text(text, Math.Clamp(s.PresenterNotesSize, 12, 120), Label);
                ft.MaxTextWidth = Math.Max(10, nb.Width - 2 * pad);
                ft.LineHeight = s.PresenterNotesSize * 1.3;
                double over = Math.Max(0, ft.Height - (nb.Height - 2 * pad));
                dc.PushClip(new RectangleGeometry(new Rect(nb.X, nb.Y, nb.Width, nb.Height)));
                dc.DrawText(ft, new Point(nb.X + pad, nb.Y + pad - over * Math.Clamp(scroll, 0, 1)));
                dc.Pop();
            }
        }
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        _base.Draw(dv);
    }

    private static void Labelled(DrawingContext dc, Int32Rect b, string label, Brush accent)
    {
        dc.DrawRectangle(Panel, null, new Rect(b.X, b.Y, b.Width, b.Height));
        var t = OffscreenSurface.Text(label, 28, accent, weight: FontWeights.Bold);
        // above the box, or inside its top-left corner when there's no room above
        double y = b.Y >= t.Height + 8 ? b.Y - t.Height - 6 : b.Y + 6;
        dc.DrawText(t, new Point(b.X + (b.Y >= t.Height + 8 ? 0 : 10), y));
    }

    private static void Centered(DrawingContext dc, Int32Rect b, string text)
    {
        if (text.Length == 0) return;
        var t = OffscreenSurface.Text(text, 30, Dim);
        dc.DrawText(t, new Point(b.X + (b.Width - t.Width) / 2, b.Y + (b.Height - t.Height) / 2));
    }

    public void Dispose()
    {
        _run = false; _wake.Set();
        _thread.Join(2000);
        _pump.Dispose();
    }
}
