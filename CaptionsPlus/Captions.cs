using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CaptionsPlus;

/// <summary>
/// What's on screen. Roll-up: words join the bottom line as they're confirmed and full lines glide up and fade out.
/// Pop-on: a block of lines builds out of sight and appears whole when it's full, the speaker pauses or 2 s have passed.
/// Thread-safe: words arrive from the speech thread, the renderer reads at the frame rate.
/// </summary>
public sealed class CaptionBoard
{
    public sealed class Item { public required string Text; public bool IsTag, IsLabel; public int Source; public double Shown; }
    public sealed class Line { public readonly List<Item> Items = new(); public int Source; public int Chars; }

    const double PopOnWaitSec = 2;             // pop-on: words never wait longer than this for their block to fill
    readonly object _gate = new();
    Settings _s;
    IReadOnlyList<Captioner.Source> _src;
    readonly List<Line> _lines = new();        // roll-up history / pop-on: the block on screen
    readonly List<Line> _pending = new();      // pop-on: the block being built
    int _lastSource = -1;
    double _lastWord = -1, _scroll, _blockShown = -1, _prevBlockGone = -1;
    List<Line> _prevBlock = new();
    public double Now => _clock.Elapsed.TotalSeconds;
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    public int Version;                          // bumps on every change

    public CaptionBoard(Settings s, IReadOnlyList<Captioner.Source> sources) { _s = s; _src = sources; }
    public void Configure(Settings s, IReadOnlyList<Captioner.Source> sources) { lock (_gate) { _s = s; _src = sources; Version++; } }

    public void Clear() { lock (_gate) { _lines.Clear(); _pending.Clear(); _prevBlock.Clear(); _lastSource = -1; _scroll = 0; Version++; } }

    bool Labels => _s.ShowLabels && _src.Count > 1;

    public void Add(int source, List<Word> words)
    {
        lock (_gate)
        {
            double t = Now;
            bool pop = _s.Mode == "popon";
            var target = pop ? _pending : _lines;
            if (pop && source != _lastSource && _pending.Count > 0) Flush(t);
            foreach (var w in words)
            {
                bool newSpeaker = source != _lastSource;
                var line = target.Count > 0 ? target[^1] : null;
                int add = w.Text.Length + (line?.Chars > 0 ? 1 : 0);
                // a sound tag sits on its own line, and the words after it start a new one
                bool tagBreak = line != null && line.Items.Count > 0 && (w.IsTag || line.Items[^1].IsTag);
                if (line == null || newSpeaker || tagBreak || line.Chars + add > _s.MaxChars)
                {
                    if (pop && target.Count >= _s.Lines) { Flush(t); target = _pending; }
                    line = new Line { Source = source };
                    target.Add(line);
                    if (newSpeaker && Labels && source < _src.Count && _src[source].Label.Length > 0)
                    {
                        var label = _src[source].Label + ":";
                        line.Items.Add(new Item { Text = label, IsLabel = true, Source = source, Shown = t });
                        line.Chars = label.Length;
                    }
                    _lastSource = source;
                }
                line.Items.Add(new Item { Text = w.Text, IsTag = w.IsTag, Source = source, Shown = t });
                line.Chars += (line.Chars > 0 ? 1 : 0) + w.Text.Length;
            }
            if (!pop) while (_lines.Count > _s.Lines + 2) { _lines.RemoveAt(0); _scroll -= 1; }
            _lastWord = t; Version++;
        }
    }

    public void PhraseEnded(int source)
    {
        lock (_gate) { if (_s.Mode == "popon" && _pending.Count > 0) Flush(Now); Version++; }
    }

    /// <summary>Pop-on: a block has just gone on screen (tests).</summary>
    public event Action<string>? BlockShown;

    void Flush(double t)
    {
        _prevBlock = new List<Line>(_lines); _prevBlockGone = t;
        _lines.Clear(); _lines.AddRange(_pending); _pending.Clear();
        foreach (var l in _lines) foreach (var i in l.Items) i.Shown = t;
        _blockShown = t; _lastWord = t;
        BlockShown?.Invoke(string.Join(' ', _lines.SelectMany(l => l.Items).Where(i => !i.IsLabel).Select(i => i.Text)));
    }

    bool PopOnDue(double t) => _s.Mode == "popon" && _pending.Count > 0 && t - _pending[0].Items[0].Shown > PopOnWaitSec;

    /// <summary>Time alone has changed the picture (pop-on wait over, or captions due to clear): draw even though no words came.</summary>
    public bool TimerDue { get { lock (_gate) return PopOnDue(Now) || _lastWord >= 0 && Now - _lastWord > _s.HoldSec; } }

    /// <summary>Lines to draw this frame: (line, row from the bottom with fractions while scrolling, opacity).</summary>
    public (List<(Line line, double row, double alpha)> rows, double rowsVisible, bool animating) Frame(double dt)
    {
        lock (_gate)
        {
            double t = Now;
            var list = new List<(Line, double, double)>();
            bool anim = false;
            double clear = 1;
            if (_lastWord >= 0 && t - _lastWord > _s.HoldSec)
            {
                clear = Math.Max(0, 1 - (t - _lastWord - _s.HoldSec) / 0.5);
                anim = clear > 0;
                if (clear <= 0) { _lines.Clear(); _prevBlock.Clear(); _lastWord = -1; _lastSource = -1; _scroll = 0; Version++; }
            }
            if (_s.Mode == "popon")
            {
                if (PopOnDue(t)) Flush(t);
                double fin = _blockShown < 0 ? 1 : Math.Clamp((t - _blockShown) / 0.25, 0, 1);
                double fout = _prevBlockGone < 0 ? 0 : 1 - Math.Clamp((t - _prevBlockGone) / 0.25, 0, 1);
                anim |= fin < 1 || fout > 0;
                for (int k = 0; k < _prevBlock.Count && fout > 0; k++) list.Add((_prevBlock[k], _prevBlock.Count - 1 - k, fout * clear));
                for (int k = 0; k < _lines.Count; k++) list.Add((_lines[k], _lines.Count - 1 - k, fin * clear));
                return (list, Math.Max(_lines.Count, fout > 0 ? _prevBlock.Count : 0), anim);
            }
            // roll-up: ease the scroll position towards the number of lines
            double target = _lines.Count;
            if (Math.Abs(target - _scroll) > 0.001) { _scroll = target - (target - _scroll) * Math.Exp(-dt / 0.09); anim = true; }
            else _scroll = target;
            for (int k = 0; k < _lines.Count; k++)
            {
                double row = (_scroll - 1) - k;              // 0 = bottom line
                if (row < -1 || row > _s.Lines) continue;
                double a = row > _s.Lines - 1 ? Math.Clamp(_s.Lines - row, 0, 1) : 1;   // the top line fades as it leaves
                a *= Math.Clamp(row + 1, 0, 1);                                         // the newest line fades in from below
                list.Add((_lines[k], row, a * clear));
                foreach (var i in _lines[k].Items) if (t - i.Shown < 0.2) anim = true;
            }
            return (list, Math.Min(_s.Lines, Math.Max(0, _scroll)), anim);
        }
    }

    public double ItemAlpha(Item i) => Math.Clamp((Now - i.Shown) / 0.18, 0, 1);
}

/// <summary>
/// Draws the board into a transparent BGRA frame. Only the caption region is redrawn each frame; word shapes are
/// cached; the shadow is our own blur (WPF's DropShadowEffect is far too slow for this).
/// </summary>
public sealed unsafe class CaptionRenderer
{
    Settings _s;
    IReadOnlyList<Captioner.Source> _src;
    public byte[] Frame = Array.Empty<byte>();
    public int Width, Height;
    Int32Rect _lastRegion;
    readonly Dictionary<(string, bool), (Geometry g, double w)> _shapes = new();
    Typeface _face = null!, _bold = null!;
    double _lineH, _space, _ascent;
    readonly Dictionary<string, Brush> _brushes = new();

    public CaptionRenderer(Settings s, IReadOnlyList<Captioner.Source> sources) { _s = s; _src = sources; Setup(); }
    public void Configure(Settings s, IReadOnlyList<Captioner.Source> sources) { _s = s; _src = sources; Setup(); }

    void Setup()
    {
        Width = _s.Width; Height = _s.Height;
        if (Frame.Length != Width * Height * 4) { Frame = GC.AllocateArray<byte>(Width * Height * 4, pinned: true); _lastRegion = Int32Rect.Empty; }
        var ff = new FontFamily(_s.Font);
        _face = new Typeface(ff, FontStyles.Normal, _s.Bold ? FontWeights.Bold : FontWeights.SemiBold, FontStretches.Normal);
        _bold = new Typeface(ff, FontStyles.Normal, FontWeights.Black, FontStretches.Normal);
        _shapes.Clear(); _brushes.Clear();
        double size = _s.FontSize * Height / 1080.0;
        var probe = new FormattedText("Hg", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, size, Brushes.White, 1.0);
        _lineH = Math.Ceiling(probe.Height * 1.12);
        _ascent = probe.Baseline;
        _space = new FormattedText("a a", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, size, Brushes.White, 1.0).WidthIncludingTrailingWhitespace
               - new FormattedText("aa", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, size, Brushes.White, 1.0).WidthIncludingTrailingWhitespace;
    }

    (Geometry g, double w) Shape(string text, bool label)
    {
        if (_shapes.TryGetValue((text, label), out var s)) return s;
        double size = _s.FontSize * Height / 1080.0;
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, label ? _bold : _face, size, Brushes.White, 1.0);
        var g = ft.BuildGeometry(new Point(0, 0)); g.Freeze();
        if (_shapes.Count > 4000) _shapes.Clear();
        return _shapes[(text, label)] = (g, ft.WidthIncludingTrailingWhitespace);
    }

    Brush Solid(string hex, double alpha = 1)
    {
        var key = hex + "|" + alpha.ToString("0.00", CultureInfo.InvariantCulture);
        if (_brushes.TryGetValue(key, out var b)) return b;
        Color c; try { c = (Color)ColorConverter.ConvertFromString(hex); } catch { c = Colors.White; }
        c.A = (byte)Math.Round(c.A * Math.Clamp(alpha, 0, 1));
        var br = new SolidColorBrush(c); br.Freeze();
        if (_brushes.Count > 2000) _brushes.Clear();
        return _brushes[key] = br;
    }

    string ColorOf(CaptionBoard.Item i)
    {
        string sp = i.Source >= 0 && i.Source < _src.Count ? _src[i.Source].Color : _s.TextColor;
        if (i.IsLabel) return sp;
        return _s.ColorText && _src.Count > 1 ? sp : _s.TextColor;
    }

    /// <summary>Renders one frame. Returns the region that changed (to resend), or Empty if nothing did.</summary>
    public Int32Rect Render(CaptionBoard board, double dt, out bool animating)
    {
        var (rows, rowsVisible, anim) = board.Frame(dt);
        animating = anim;
        double margin = _s.MarginPct / 100.0;
        double pad = _s.Box == "none" ? 0 : _s.BoxPadding * Height / 1080.0;
        double maxW = Width * (1 - 2 * margin) - 2 * pad;
        double shadowRoom = _s.Shadow ? (_s.ShadowOffset + _s.ShadowSoft * 2) * Height / 1080.0 + 2 : 2;
        // the caption region: room for all lines plus one scrolling in, plus the shadow
        int regionH = (int)Math.Ceiling((_s.Lines + 1) * _lineH + 2 * pad + shadowRoom);
        int regionW = (int)Math.Ceiling(Width * (1 - 2 * margin) + shadowRoom);
        int rx = (int)Math.Floor(Width * margin), ry = _s.Position == "top" ? (int)Math.Floor(Height * margin) : (int)Math.Floor(Height * (1 - margin) - regionH + shadowRoom);
        rx = Math.Clamp(rx, 0, Width - 1); ry = Math.Clamp(ry, 0, Height - 1);
        regionW = Math.Min(regionW, Width - rx); regionH = Math.Min(regionH, Height - ry);
        var region = new Int32Rect(rx, ry, regionW, regionH);

        // layout: x of every item, line widths
        var laid = new List<(CaptionBoard.Line line, double row, double alpha, double width, List<(CaptionBoard.Item it, Geometry g, double x)> parts)>();
        double widest = 0;
        foreach (var (line, row, alpha) in rows)
        {
            var parts = new List<(CaptionBoard.Item, Geometry, double)>();
            double x = 0;
            foreach (var it in line.Items)
            {
                var (g, w) = Shape(it.Text, it.IsLabel);
                if (parts.Count > 0) x += _space;
                parts.Add((it, g, x));
                x += w;
            }
            widest = Math.Max(widest, Math.Min(x, maxW));
            laid.Add((line, row, alpha, Math.Min(x, maxW), parts));
        }

        // bottom of the text block inside the region (top position: rows grow downward from the top)
        double baseBottom = _s.Position == "top" ? pad + rowsVisible * _lineH : regionH - shadowRoom - pad;
        double boxW = _s.BoxFullWidth ? maxW : widest;
        double CenterX(double w) => _s.Align == "left" ? pad : (regionW - shadowRoom) / 2 - w / 2;

        var dv = new DrawingVisual();
        BitmapSource? shadowBmp = null;
        double so = _s.ShadowOffset * Height / 1080.0;
        if (_s.Shadow && laid.Count > 0)
        {
            var sv = new DrawingVisual();
            using (var sc = sv.RenderOpen())
                foreach (var l in laid) DrawLine(sc, board, l, baseBottom, CenterX, true);
            var srtb = new RenderTargetBitmap(regionW, regionH, 96, 96, PixelFormats.Pbgra32);
            srtb.Render(sv);
            var px = new byte[regionW * regionH * 4];
            srtb.CopyPixels(px, regionW * 4, 0);
            int radius = (int)Math.Round(_s.ShadowSoft * Height / 1080.0);
            if (radius > 0) Blur.Alpha(px, regionW, regionH, radius);
            var col = Solid(_s.ShadowColor) is SolidColorBrush sb ? sb.Color : Colors.Black;
            Blur.Tint(px, col, _s.ShadowOpacity);
            shadowBmp = BitmapSource.Create(regionW, regionH, 96, 96, PixelFormats.Pbgra32, null, px, regionW * 4);
            shadowBmp.Freeze();
        }

        using (var dc = dv.RenderOpen())
        {
            if (laid.Count > 0 && _s.Box != "none")
            {
                double r = _s.BoxRadius * Height / 1080.0;
                if (_s.Box == "block")
                {
                    double maxAlpha = laid.Max(l => l.alpha);
                    double h = Math.Max(1, Math.Min(rowsVisible, _s.Lines)) * _lineH + 2 * pad;
                    double top = _s.Position == "top" ? 0 : baseBottom + pad - h;
                    double w = boxW + 2 * pad;
                    dc.DrawRoundedRectangle(Solid(_s.BoxColor, _s.BoxOpacity * maxAlpha), null, new Rect(CenterX(boxW) - pad, top, w, h), r, r);
                }
                else
                    foreach (var l in laid)
                    {
                        double bottom = baseBottom - l.row * _lineH;
                        double w = (_s.BoxFullWidth ? maxW : l.width) + 2 * pad * 0.6;
                        dc.DrawRoundedRectangle(Solid(_s.BoxColor, _s.BoxOpacity * l.alpha), null,
                            new Rect(CenterX(_s.BoxFullWidth ? maxW : l.width) - pad * 0.6, bottom - _lineH - pad * 0.25, w, _lineH + pad * 0.5), r, r);
                    }
            }
            if (shadowBmp != null) dc.DrawImage(shadowBmp, new Rect(so, so, regionW, regionH));
            foreach (var l in laid) DrawLine(dc, board, l, baseBottom, CenterX, false);
        }
        var rtb = new RenderTargetBitmap(regionW, regionH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);

        // into the full frame: clear what was drawn last time, then copy the region (premultiplied -> straight alpha for NDI)
        var changed = Union(_lastRegion, region);
        fixed (byte* f = Frame)
        {
            if (!_lastRegion.IsEmpty)
                for (int y = _lastRegion.Y; y < _lastRegion.Y + _lastRegion.Height; y++)
                    new Span<byte>(f + ((long)y * Width + _lastRegion.X) * 4, _lastRegion.Width * 4).Clear();
            var px = new byte[regionW * regionH * 4];
            rtb.CopyPixels(px, regionW * 4, 0);
            for (int y = 0; y < regionH; y++)
            {
                byte* row = f + ((long)(ry + y) * Width + rx) * 4;
                int o = y * regionW * 4;
                for (int x = 0; x < regionW; x++, o += 4)
                {
                    byte a = px[o + 3];
                    if (a == 0) continue;
                    if (a == 255) { row[x * 4] = px[o]; row[x * 4 + 1] = px[o + 1]; row[x * 4 + 2] = px[o + 2]; row[x * 4 + 3] = 255; continue; }
                    row[x * 4] = (byte)Math.Min(255, px[o] * 255 / a); row[x * 4 + 1] = (byte)Math.Min(255, px[o + 1] * 255 / a);
                    row[x * 4 + 2] = (byte)Math.Min(255, px[o + 2] * 255 / a); row[x * 4 + 3] = a;
                }
            }
        }
        _lastRegion = laid.Count > 0 ? region : Int32Rect.Empty;
        return changed;
    }

    void DrawLine(DrawingContext dc, CaptionBoard board, (CaptionBoard.Line line, double row, double alpha, double width, List<(CaptionBoard.Item it, Geometry g, double x)> parts) l,
                  double baseBottom, Func<double, double> centerX, bool shadow)
    {
        double bottom = baseBottom - l.row * _lineH;
        double top = bottom - _lineH + (_lineH - _ascent * 1.25) / 2;
        double x0 = centerX(l.width);
        Pen? pen = !shadow && _s.OutlineWidth > 0 ? new Pen(Solid(_s.OutlineColor, l.alpha), _s.OutlineWidth * Height / 1080.0 * 2) { LineJoin = PenLineJoin.Round } : null;
        foreach (var (it, g, x) in l.parts)
        {
            double a = l.alpha * board.ItemAlpha(it);
            if (a <= 0.003) continue;
            dc.PushTransform(new TranslateTransform(x0 + x, top));
            if (shadow) dc.DrawGeometry(Solid("#000000", a), null, g);
            else
            {
                if (pen != null) dc.DrawGeometry(null, new Pen(Solid(_s.OutlineColor, a), pen.Thickness) { LineJoin = PenLineJoin.Round }, g);
                dc.DrawGeometry(Solid(ColorOf(it), a), null, g);
            }
            dc.Pop();
        }
    }

    static Int32Rect Union(Int32Rect a, Int32Rect b)
    {
        if (a.IsEmpty) return b; if (b.IsEmpty) return a;
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new Int32Rect(x, y, Math.Max(a.X + a.Width, b.X + b.Width) - x, Math.Max(a.Y + a.Height, b.Y + b.Height) - y);
    }
}

static class Blur
{
    /// <summary>Three-pass box blur of the alpha channel (≈ gaussian), in place.</summary>
    public static void Alpha(byte[] px, int w, int h, int r)
    {
        var a = new float[w * h]; var t = new float[w * h];
        for (int i = 0; i < a.Length; i++) a[i] = px[i * 4 + 3];
        int rr = Math.Max(1, r / 2);
        for (int pass = 0; pass < 3; pass++) { Horizontal(a, t, w, h, rr); Vertical(t, a, w, h, rr); }
        for (int i = 0; i < a.Length; i++) px[i * 4 + 3] = (byte)Math.Clamp(a[i], 0, 255);
    }
    static void Horizontal(float[] s, float[] d, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int y = 0; y < h; y++)
        {
            int o = y * w; float acc = 0;
            for (int x = -r; x <= r; x++) acc += s[o + Math.Clamp(x, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                d[o + x] = acc * inv;
                acc += s[o + Math.Min(x + r + 1, w - 1)] - s[o + Math.Max(x - r, 0)];
            }
        }
    }
    static void Vertical(float[] s, float[] d, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int x = 0; x < w; x++)
        {
            float acc = 0;
            for (int y = -r; y <= r; y++) acc += s[Math.Clamp(y, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                d[y * w + x] = acc * inv;
                acc += s[Math.Min(y + r + 1, h - 1) * w + x] - s[Math.Max(y - r, 0) * w + x];
            }
        }
    }
    /// <summary>Colour the (blurred) alpha as premultiplied shadow colour.</summary>
    public static void Tint(byte[] px, Color c, double opacity)
    {
        for (int i = 0; i < px.Length; i += 4)
        {
            int a = (int)(px[i + 3] * opacity);
            px[i] = (byte)(c.B * a / 255); px[i + 1] = (byte)(c.G * a / 255); px[i + 2] = (byte)(c.R * a / 255); px[i + 3] = (byte)a;
        }
    }
}
