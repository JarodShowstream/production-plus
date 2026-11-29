using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TimerPlus;

/// <summary>
/// Draws a clock face on a transparent frame. Digits sit in fixed-width cells so the time never
/// shuffles sideways as it counts. Output is straight (un-premultiplied) BGRA, as NDI expects.
/// </summary>
public sealed class ClockRenderer
{
    private readonly int _w, _h;
    private readonly Settings _s;
    private readonly Typeface _face;
    private readonly double _capRatio, _digitAdvance;   // per 1 px of font size
    public byte[] Buffer { get; }

    public ClockRenderer(Settings s)
    {
        _s = s; _w = s.Width; _h = s.Height;
        _face = MakeTypeface(s.Font);
        var probe = Text("0", 100);
        var g = probe.BuildGeometry(new Point(0, 0)).Bounds;
        _capRatio = Math.Max(0.4, g.Height / 100.0);
        double adv = 0;
        for (char c = '0'; c <= '9'; c++) adv = Math.Max(adv, Text(c.ToString(), 100).WidthIncludingTrailingWhitespace);
        _digitAdvance = adv / 100.0;
        Buffer = GC.AllocateArray<byte>(_w * _h * 4, pinned: true);
    }

    private static Typeface MakeTypeface(string font)
    {
        // "Bahnschrift SemiBold" â†’ family Bahnschrift, weight SemiBold
        string fam = font; var weight = FontWeights.Normal;
        foreach (var (suffix, wgt) in new[] { (" SemiBold", FontWeights.SemiBold), (" Bold", FontWeights.Bold), (" Light", FontWeights.Light) })
            if (font.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { fam = font[..^suffix.Length]; weight = wgt; break; }
        return new Typeface(new FontFamily(fam + ", Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal);
    }

    private FormattedText Text(string s, double size) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, size, Brushes.White, 1.0);

    /// <summary>Lay the string out in tabular cells and return its outline, baseline at y.</summary>
    private (Geometry geo, double width) Shape(string s, double fontSize, double x, double baseline)
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        double cell = _digitAdvance * fontSize, pos = x;
        foreach (char c in s)
        {
            var ft = Text(c.ToString(), fontSize);
            double adv = char.IsDigit(c) ? cell : ft.WidthIncludingTrailingWhitespace * (c == ':' ? 0.9 : 1.0);
            double gx = pos + (adv - ft.WidthIncludingTrailingWhitespace) / 2;
            group.Children.Add(ft.BuildGeometry(new Point(gx, baseline - ft.Baseline)));
            pos += adv;
        }
        group.Freeze();
        return (group, pos - x);
    }

    private double Measure(string s, double fontSize)
    {
        double cell = _digitAdvance * fontSize, w = 0;
        foreach (char c in s) w += char.IsDigit(c) ? cell : Text(c.ToString(), fontSize).WidthIncludingTrailingWhitespace * (c == ':' ? 0.9 : 1.0);
        return w;
    }

    /// <summary>Render the face. Returns a frozen premultiplied bitmap for previews; Buffer holds the NDI frame.</summary>
    public unsafe BitmapSource Render(ClockFace face)
    {
        double digitH = _h * _s.SizePct / 100.0;
        bool board = face.Lines.Count > 1;
        if (board) digitH = Math.Min(digitH, _h * 0.9 / (face.Lines.Count * 1.35));   // three rows must fit
        double fs = digitH / _capRatio;
        double labelFs = fs * 0.32, suffixFs = fs * 0.42, titleFs = fs * 0.34;
        double rowGap = digitH * 0.35;

        // measure
        var rows = new List<(FaceLine line, double valueW, double suffixW)>();
        double labelW = 0;
        foreach (var l in face.Lines)
        {
            double vw = Measure(l.Value, fs);
            double sw = l.Suffix.Length > 0 ? Text(" " + l.Suffix, suffixFs).WidthIncludingTrailingWhitespace : 0;
            rows.Add((l, vw, sw));
            if (l.Label.Length > 0) labelW = Math.Max(labelW, Text(l.Label, labelFs).WidthIncludingTrailingWhitespace);
        }
        double labelGap = labelW > 0 ? fs * 0.35 : 0;
        double valueColW = rows.Max(r => r.valueW + r.suffixW);
        double blockW = labelW + labelGap + valueColW;
        bool hasTitle = face.Title.Length > 0;
        double titleH = hasTitle ? titleFs * 1.25 : 0;
        if (hasTitle) blockW = Math.Max(blockW, Text(face.Title, titleFs).WidthIncludingTrailingWhitespace);
        double blockH = titleH + rows.Count * digitH + (rows.Count - 1) * rowGap;

        // scale down if it would not fit the frame
        double maxW = _w * 0.92, maxH = _h * 0.92;
        double k = Math.Min(1, Math.Min(maxW / blockW, maxH / blockH));
        if (k < 1)
        {
            digitH *= k; fs *= k; labelFs *= k; suffixFs *= k; titleFs *= k; rowGap *= k; labelW *= k; labelGap *= k;
            valueColW *= k; blockW *= k; blockH *= k; titleH *= k;
            rows = rows.Select(r => (r.line, r.valueW * k, r.suffixW * k)).ToList();
        }

        // place
        double mx = _w * 0.05, my = _h * 0.06;
        string pos = _s.Position;
        double bx = pos.Contains("left") ? mx : pos.Contains("right") ? _w - mx - blockW : (_w - blockW) / 2;
        double by = pos.StartsWith("top") ? my : pos.StartsWith("bottom") ? _h - my - blockH : (_h - blockH) / 2;
        bool alignRight = pos.Contains("right");

        var fills = new List<(Geometry g, Brush b)>();
        if (hasTitle)
        {
            var tft = Text(face.Title, titleFs);
            double tx = alignRight ? bx + blockW - tft.WidthIncludingTrailingWhitespace : pos.Contains("left") ? bx : bx + (blockW - tft.WidthIncludingTrailingWhitespace) / 2;
            fills.Add((tft.BuildGeometry(new Point(tx, by)), Brush(ChooseNormal())));
        }
        double y = by + titleH;
        foreach (var (line, vw, sw) in rows)
        {
            double baseline = y + digitH;
            var brush = Brush(line.Color);
            if (line.Label.Length > 0)
            {
                var lf = Text(line.Label, labelFs);
                fills.Add((lf.BuildGeometry(new Point(bx, baseline - lf.Baseline)), Brush(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF))));
            }
            // values: right-aligned in their column on a board, centred/edge-aligned for a single clock
            double colX = bx + labelW + labelGap;
            double vx = board ? colX + valueColW - (vw + sw)
                      : alignRight ? bx + blockW - (vw + sw) : pos.Contains("left") ? bx : bx + (blockW - vw - sw) / 2;
            var (geo, _) = Shape(line.Value, fs, vx, baseline);
            fills.Add((geo, brush));
            if (sw > 0)
            {
                var sf = Text(" " + line.Suffix, suffixFs);
                fills.Add((sf.BuildGeometry(new Point(vx + vw, baseline - sf.Baseline)), brush));
            }
            y += digitH + rowGap;
        }

        // draw â€” only the area around the text (plus room for the shadow/glow) is rendered, then placed in the frame
        double sz = _s.ShadowSize / 100.0;
        var shadowColor = ClockEngine.Parse(_s.ShadowColor, Colors.Black);
        // Amount 0 = no edge at all; it then grows steadily: size, spread and strength all scale with the amount.
        bool fx = _s.Shadow is "shadow" or "glow" && sz > 0.005;
        double depth = _s.Shadow == "shadow" ? digitH * 0.09 * sz : 0;
        double blur = Math.Max(1, digitH * (_s.Shadow == "glow" ? 0.20 : 0.10) * sz);
        double penW = digitH * 0.035 * sz;
        double strength = Math.Min(1.0, 0.25 + 0.75 * sz);
        Rect bounds = Rect.Empty;
        foreach (var (g, _) in fills) bounds.Union(g.Bounds);
        double padPx = 4 + (fx ? blur + depth + penW : 0);
        bounds.Inflate(padPx, padPx);
        bounds.Intersect(new Rect(0, 0, _w, _h));
        int rx = Math.Max(0, (int)Math.Floor(bounds.X)), ry = Math.Max(0, (int)Math.Floor(bounds.Y));
        int rw = bounds.IsEmpty ? 0 : Math.Min(_w - rx, (int)Math.Ceiling(bounds.Right) - rx);
        int rh = bounds.IsEmpty ? 0 : Math.Min(_h - ry, (int)Math.Ceiling(bounds.Bottom) - ry);

        ClearRect(_prev);
        _prev = new Int32Rect(rx, ry, Math.Max(0, rw), Math.Max(0, rh));
        if (rw > 0 && rh > 0)
        {
            // 1) the text itself
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.PushTransform(new TranslateTransform(-rx, -ry));
                foreach (var (g, b) in fills) dc.DrawGeometry(b, null, g);
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(rw, rh, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var text = new byte[rw * rh * 4];
            rtb.CopyPixels(text, rw * 4, 0);

            float[]? shade = null;
            if (fx)
            {
                // 2) the shadow / glow: a blurred silhouette (thickened for glow), done here rather than with a WPF
                //    effect, which renders in software and is far too slow to land every second on time
                var mv = new DrawingVisual();
                using (var dc = mv.RenderOpen())
                {
                    dc.PushTransform(new TranslateTransform(-rx + depth * 0.7071, -ry + depth * 0.7071));
                    var pen = _s.Shadow == "glow" && penW > 0.3 ? new Pen(Brushes.White, penW * 2) { LineJoin = PenLineJoin.Round } : null;
                    foreach (var (g, _) in fills) dc.DrawGeometry(Brushes.White, pen, g);
                    dc.Pop();
                }
                var mrtb = new RenderTargetBitmap(rw, rh, 96, 96, PixelFormats.Pbgra32);
                mrtb.Render(mv);
                var m = new byte[rw * rh * 4];
                mrtb.CopyPixels(m, rw * 4, 0);
                shade = BlurAlpha(m, rw, rh, blur / 2.0);
            }
            Composite(text, shade, rw, rh, rx, ry, shadowColor, (_s.Shadow == "glow" ? 1.0 : 0.85) * strength);
        }
        return Preview();
    }

    /// <summary>Alpha channel of a premultiplied image, blurred (three box passes â‰ˆ Gaussian) at half resolution.</summary>
    private static float[] BlurAlpha(byte[] img, int w, int h, double radius)
    {
        int hw = (w + 1) / 2, hh = (h + 1) / 2;
        var a = new float[hw * hh];
        for (int y = 0; y < hh; y++)
            for (int x = 0; x < hw; x++)
            {
                int sx = x * 2, sy = y * 2, n = 0; float sum = 0;
                for (int dy = 0; dy < 2 && sy + dy < h; dy++)
                    for (int dx = 0; dx < 2 && sx + dx < w; dx++) { sum += img[((sy + dy) * w + sx + dx) * 4 + 3]; n++; }
                a[y * hw + x] = sum / n / 255f;
            }
        int r = Math.Max(1, (int)Math.Round(radius / 2 / 1.7));   // half-res, spread over three passes
        var tmp = new float[a.Length];
        for (int pass = 0; pass < 3; pass++) { BoxH(a, tmp, hw, hh, r); BoxV(tmp, a, hw, hh, r); }
        // back to full resolution (nearest; the blur hides it)
        var full = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            int yy = Math.Min(hh - 1, y / 2);
            for (int x = 0; x < w; x++) full[y * w + x] = a[yy * hw + Math.Min(hw - 1, x / 2)];
        }
        return full;
    }

    private static void BoxH(float[] src, float[] dst, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int y = 0; y < h; y++)
        {
            int o = y * w; float acc = 0;
            for (int x = -r; x <= r; x++) acc += src[o + Math.Clamp(x, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                dst[o + x] = acc * inv;
                acc += src[o + Math.Min(w - 1, x + r + 1)] - src[o + Math.Max(0, x - r)];
            }
        }
    }

    private static void BoxV(float[] src, float[] dst, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int x = 0; x < w; x++)
        {
            float acc = 0;
            for (int y = -r; y <= r; y++) acc += src[Math.Clamp(y, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = acc * inv;
                acc += src[Math.Min(h - 1, y + r + 1) * w + x] - src[Math.Max(0, y - r) * w + x];
            }
        }
    }

    /// <summary>Text over its shadow, written into the frame as straight (un-premultiplied) BGRA.</summary>
    private unsafe void Composite(byte[] text, float[]? shade, int rw, int rh, int rx, int ry, Color sc, double opacity)
    {
        float op = (float)opacity;
        fixed (byte* frame = Buffer)
            for (int y = 0; y < rh; y++)
            {
                byte* dst = frame + ((long)(ry + y) * _w + rx) * 4;
                for (int x = 0; x < rw; x++)
                {
                    int i = (y * rw + x) * 4;
                    float ta = text[i + 3] / 255f;
                    float sa = shade == null ? 0 : Math.Min(1f, shade[y * rw + x] * 1.3f) * op;
                    // premultiplied "over": text on top of shadow
                    float oa = ta + sa * (1 - ta);
                    byte* d = dst + x * 4;
                    if (oa <= 0.002f) { *(uint*)d = 0; continue; }
                    float k = 1 - ta;
                    float b = text[i] / 255f + sc.B / 255f * sa * k;
                    float g = text[i + 1] / 255f + sc.G / 255f * sa * k;
                    float rr = text[i + 2] / 255f + sc.R / 255f * sa * k;
                    d[0] = (byte)Math.Min(255, b / oa * 255 + 0.5f);
                    d[1] = (byte)Math.Min(255, g / oa * 255 + 0.5f);
                    d[2] = (byte)Math.Min(255, rr / oa * 255 + 0.5f);
                    d[3] = (byte)Math.Min(255, oa * 255 + 0.5f);
                }
            }
    }

    private Int32Rect _prev = Int32Rect.Empty;

    private unsafe void ClearRect(Int32Rect r)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        fixed (byte* p = Buffer)
            for (int y = r.Y; y < r.Y + r.Height; y++)
                new Span<byte>(p + ((long)y * _w + r.X) * 4, r.Width * 4).Clear();
    }

    /// <summary>Half-size copy of the frame for the window (straight alpha).</summary>
    private unsafe BitmapSource Preview()
    {
        int pw = _w / 2, ph = _h / 2;
        var small = new byte[pw * ph * 4];
        fixed (byte* src = Buffer)
        fixed (byte* dst = small)
        {
            uint* s = (uint*)src; uint* d = (uint*)dst;
            for (int y = 0; y < ph; y++)
            {
                uint* srow = s + (long)y * 2 * _w; uint* drow = d + (long)y * pw;
                for (int x = 0; x < pw; x++) drow[x] = srow[x * 2];
            }
        }
        var bmp = BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Bgra32, null, small, pw * 4);
        bmp.Freeze();
        return bmp;
    }

    private Color ChooseNormal() => ClockEngine.Parse(_s.ColorNormal, Colors.White);

    private static Brush Brush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
