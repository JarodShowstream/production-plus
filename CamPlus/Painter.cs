using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CamPlus;

/// <summary>Vector drawing of every placeholder; used both for NDI frames and for UI previews.</summary>
public static class Painter
{
    static Brush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    static readonly FontFamily NumberFont = PickFont("Impact", "Bahnschrift", "Arial Black");
    static readonly FontFamily UiFont = PickFont("Bahnschrift", "Segoe UI");
    static readonly FontFamily MonoFont = PickFont("Cascadia Mono", "Consolas");

    static FontFamily PickFont(params string[] names)
    {
        foreach (var n in names)
            if (Fonts.SystemFontFamilies.Any(f => string.Equals(f.Source, n, StringComparison.OrdinalIgnoreCase)))
                return new FontFamily(n);
        return new FontFamily("Segoe UI");
    }

    static Geometry TextGeo(string s, FontFamily f, FontWeight w, double size, FontStretch? stretch = null)
    {
        var ft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(f, FontStyles.Normal, w, stretch ?? FontStretches.Normal), size, Brushes.White, 1.0);
        return ft.BuildGeometry(new Point(0, 0));
    }

    /// <summary>Draws geometry scaled to fit (maxW, capH) and centred on (cx, cy) by its ink bounds.</summary>
    static void DrawCentered(DrawingContext dc, Geometry g, Brush fill, double cx, double cy, double maxW, double maxH)
    {
        var b = g.Bounds;
        if (b.IsEmpty || b.Width <= 0) return;
        double k = Math.Min(maxH / b.Height, maxW / b.Width);
        var t = new TransformGroup();
        t.Children.Add(new TranslateTransform(-(b.Left + b.Width / 2), -(b.Top + b.Height / 2)));
        t.Children.Add(new ScaleTransform(k, k));
        t.Children.Add(new TranslateTransform(cx, cy));
        dc.PushTransform(t);
        dc.DrawGeometry(fill, null, g);
        dc.Pop();
    }

    // ---------------------------------------------------------------- brand
    static Color C(uint rgb, byte a = 255) => Color.FromArgb(a, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    static Brush F(Brush b) { b.Freeze(); return b; }

    // Placeholder+ scheme (matches the app icon): cyan -> blue -> purple, pink accent
    const uint Cyan = 0x19D3FF, Blue = 0x3B5BFF, Purple = 0xB030F0, Pink = 0xFF4081;

    static readonly object ImgGate = new();
    static ImageSource? _logo, _ss;
    static ImageSource? Img(ref ImageSource? slot, string name)
    {
        lock (ImgGate)
        {
            if (slot != null) return slot;
            try
            {
                var b = new System.Windows.Media.Imaging.BitmapImage();
                b.BeginInit();
                b.UriSource = new Uri($"pack://application:,,,/Assets/{name}", UriKind.Absolute);
                b.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                b.EndInit(); b.Freeze();
                slot = b;
            }
            catch { }
            return slot;
        }
    }
    static ImageSource? AppLogo => Img(ref _logo, "placeholderplus_1024.png");
    static ImageSource? Showstream => Img(ref _ss, "showstream-white.png");

    static FormattedText Text(string s, double size, Brush b, FontWeight w, string font = "Bahnschrift", FontStretch? st = null) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily(font + ", Segoe UI"), FontStyles.Normal, w, st ?? FontStretches.SemiCondensed), size, b, 1.0);

    static FormattedText FitText(string s, double size, double maxW, Brush b, FontWeight w)
    {
        var t = Text(s, size, b, w);
        if (t.Width > maxW) t = Text(s, size * maxW / t.Width, b, w);
        return t;
    }

    /// <summary>Darkened brand gradient with glow + vignette, as on PPT+'s stills.</summary>
    static void BrandBackground(DrawingContext dc, double w, double h, Point glowAt)
    {
        var full = new Rect(0, 0, w, h);
        dc.DrawRectangle(F(new LinearGradientBrush(new GradientStopCollection { new(C(Cyan), 0), new(C(Blue), 0.45), new(C(Purple), 1) },
            new Point(0, 0), new Point(1, 1))), null, full);
        dc.DrawRectangle(F(new SolidColorBrush(C(0x0B0A12, 205))), null, full);
        dc.DrawRectangle(F(new RadialGradientBrush(C(Blue, 130), C(Blue, 0)) { Center = glowAt, GradientOrigin = glowAt, RadiusX = 0.36, RadiusY = 0.6 }), null, full);
        dc.DrawRectangle(F(new RadialGradientBrush(C(0, 0), C(0, 150)) { RadiusX = 0.75, RadiusY = 0.85 }), null, full);
    }

    static void NdiPill(DrawingContext dc, double h, string ndiName, bool onLight)
    {
        var dim = F(new SolidColorBrush(onLight ? C(0x000000, 190) : C(0xFFFFFF, 175)));
        var nt = Text("NDI  ·  " + ndiName, h * 0.022, dim, FontWeights.SemiBold, "Segoe UI", FontStretches.Normal);
        double px = h * 0.04, py = h * 0.04, pad = h * 0.012, ph = nt.Height + pad * 1.2;
        dc.DrawRoundedRectangle(F(new SolidColorBrush(onLight ? C(0x000000, 14) : C(0xFFFFFF, 22))),
            new Pen(F(new SolidColorBrush(onLight ? C(0x000000, 40) : C(0xFFFFFF, 40))), 1),
            new Rect(px, py, nt.Width + pad * 2.4, ph), ph / 2, ph / 2);
        dc.DrawText(nt, new Point(px + pad * 1.2, py + pad * 0.6));
    }

    /// <summary>App logo top-right.</summary>
    static void LogoCorner(DrawingContext dc, double w, double h)
    {
        if (AppLogo is not { } logo) return;
        double ls = h * 0.085, m = h * 0.035;
        dc.DrawImage(logo, new Rect(w - ls - m, m, ls, ls));
    }

    /// <summary>Showstream logo; white, or tinted black for light backgrounds.</summary>
    static void ShowstreamLogo(DrawingContext dc, Rect r, bool black, double opacity)
    {
        if (Showstream is not { } ss) return;
        dc.PushOpacity(opacity);
        if (black)
        {
            dc.PushOpacityMask(F(new ImageBrush(ss) { Stretch = Stretch.Fill, ViewportUnits = BrushMappingMode.Absolute, Viewport = r }));
            dc.DrawRectangle(Brushes.Black, null, r);
            dc.Pop();
        }
        else dc.DrawImage(ss, r);
        dc.Pop();
    }
    static Rect SsRect(double cx, double bottom, double height)
    {
        double ar = Showstream is System.Windows.Media.Imaging.BitmapSource b && b.PixelHeight > 0 ? (double)b.PixelWidth / b.PixelHeight : 2.6;
        double sw = height * ar;
        return new Rect(cx - sw / 2, bottom - height, sw, height);
    }

    // ---------------------------------------------------------------- camera
    /// <param name="style">"brand" (Placeholder+ gradient) or "light" (plain white, the classic look)</param>
    public static void Camera(DrawingContext dc, double w, double h, string label, string style, string ndiName)
    {
        label = (label ?? "").Trim();
        if (style == "light") { CameraLight(dc, w, h, label, ndiName); return; }

        double s = h / 1080.0, cx = w / 2;
        BrandBackground(dc, w, h, new Point(0.5, 0.36));

        // hero: white head-and-shoulders with the number knocked out in deep navy
        var white = Brushes.White;
        var ink = F(new SolidColorBrush(C(0x15123A)));
        double hy = 300 * s, hr = 150 * s;
        dc.DrawEllipse(white, null, new Point(cx, hy), hr, hr * 1.035);
        double bodyTop = hy + hr * 1.035 + 16 * s, bodyBottom = 700 * s, bw = 436 * s;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, bodyBottom)));
        dc.DrawRoundedRectangle(white, null, new Rect(cx - bw / 2, bodyTop, bw, 520 * s), 122 * s, 122 * s);
        dc.Pop();
        if (label.Length > 0)
            DrawCentered(dc, TextGeo(label, NumberFont, FontWeights.Bold, 200), ink, cx, hy - 14 * s, 220 * s, 150 * s);

        // title + accent bar
        var t = FitText((ndiName ?? "").ToUpperInvariant(), 84 * s, w * 0.8, white, FontWeights.Bold);
        double ty = bodyBottom + 34 * s;
        dc.DrawText(t, new Point((w - t.Width) / 2, ty));
        double barW = 170 * s, barH = 9 * s, by = ty + t.Height + 16 * s;
        dc.DrawRoundedRectangle(F(new LinearGradientBrush(C(Cyan), C(Pink), 0)), null, new Rect(cx - barW / 2, by, barW, barH), barH / 2, barH / 2);

        NdiPill(dc, h, ndiName ?? "", onLight: false);
        LogoCorner(dc, w, h);
        ShowstreamLogo(dc, SsRect(cx, h - 50 * s, 66 * s), black: false, opacity: 0.9);
    }

    /// <summary>The classic white placeholder from the reference images, with small app + Showstream marks.</summary>
    static void CameraLight(DrawingContext dc, double w, double h, string label, string ndiName)
    {
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
        double s = h / 1080.0, cx = w / 2;
        dc.DrawEllipse(Brushes.Black, null, new Point(cx, 352 * s), 203.5 * s, 211 * s);
        dc.DrawRoundedRectangle(Brushes.Black, null, new Rect(cx - 296 * s, 584 * s, 592 * s, 700 * s), 165 * s, 165 * s);
        if (label.Length > 0)
            DrawCentered(dc, TextGeo(label, NumberFont, FontWeights.Bold, 200), Brushes.White, cx, 330 * s, 300 * s, 205 * s);

        NdiPill(dc, h, ndiName ?? "", onLight: true);
        LogoCorner(dc, w, h);
        var r = SsRect(0, h - 40 * s, 52 * s);
        r.X = w - r.Width - 40 * s;
        ShowstreamLogo(dc, r, black: true, opacity: 0.75);
    }

    // ---------------------------------------------------------------- test signal
    static readonly Brush Gray40 = B(104, 104, 104), W75 = B(191, 191, 191), Y75 = B(191, 191, 0), C75 = B(0, 191, 191),
        G75 = B(0, 191, 0), M75 = B(191, 0, 191), R75 = B(191, 0, 0), Bl75 = B(0, 0, 191),
        C100 = B(0, 255, 255), Y100 = B(255, 255, 0), R100 = B(255, 0, 0), Bl100 = B(0, 0, 255),
        W100 = B(255, 255, 255), Gray15 = B(38, 38, 38), Blk = B(0, 0, 0),
        Plus2 = B(5, 5, 5), Plus4 = B(10, 10, 10);

    /// <summary>SMPTE RP 219-style HD colour bars (simplified).</summary>
    public static void Bars(DrawingContext dc, double w, double h, string pattern)
    {
        if (pattern == "black") { dc.DrawRectangle(Blk, null, new Rect(0, 0, w, h)); return; }
        if (pattern == "ramp")
        {
            var lg = new LinearGradientBrush(Colors.Black, Colors.White, 0); lg.Freeze();
            dc.DrawRectangle(lg, null, new Rect(0, 0, w, h * 0.5));
            int steps = 11;
            for (int i = 0; i < steps; i++)
            {
                byte v = (byte)Math.Round(255.0 * i / (steps - 1));
                dc.DrawRectangle(B(v, v, v), null, new Rect(Math.Floor(w * i / steps), h * 0.5, Math.Ceiling(w / steps) + 1, h * 0.5));
            }
            return;
        }

        double side = w / 8, bw = (w - 2 * side) / 7;
        double r1 = Math.Round(h * 7 / 12), r2 = Math.Round(h * 8 / 12), r3 = Math.Round(h * 9 / 12);
        void Rc(Brush b, double x0, double y0, double x1, double y1) =>
            dc.DrawRectangle(b, null, new Rect(Math.Floor(x0), y0, Math.Ceiling(x1) - Math.Floor(x0), y1 - y0));

        // row 1: 75% bars between 40% grey pillars
        Rc(Gray40, 0, 0, side, r1); Rc(Gray40, w - side, 0, w, r1);
        var top = new[] { W75, Y75, C75, G75, M75, R75, Bl75 };
        for (int i = 0; i < 7; i++) Rc(top[i], side + i * bw, 0, side + (i + 1) * bw, r1);

        // row 2: 100% cyan | 100% white | 75% grey | 100% blue
        Rc(C100, 0, r1, side, r2); Rc(W100, side, r1, side + bw, r2); Rc(W75, side + bw, r1, w - side, r2); Rc(Bl100, w - side, r1, w, r2);

        // row 3: 100% yellow | black→white ramp | 100% red
        Rc(Y100, 0, r2, side, r3); Rc(R100, w - side, r2, w, r3);
        var ramp = new LinearGradientBrush(Colors.Black, Colors.White, 0); ramp.Freeze();
        dc.DrawRectangle(ramp, null, new Rect(side, r2, w - 2 * side, r3 - r2));

        // row 4: 15% grey | black | 100% white | black | PLUGE (0, +2%, 0, +4%) | black | 15% grey
        Rc(Gray15, 0, r3, side, h); Rc(Gray15, w - side, r3, w, h);
        double x = side;
        Rc(Blk, x, r3, x + bw * 1.5, h); x += bw * 1.5;
        Rc(W100, x, r3, x + bw * 2, h); x += bw * 2;
        Rc(Blk, x, r3, x + bw * 1.5, h); x += bw * 1.5;
        double p = bw / 3;
        Rc(Blk, x, r3, x + p, h); Rc(Plus2, x + p, r3, x + 2 * p, h); Rc(Blk, x + 2 * p, r3, x + 3 * p, h); Rc(Plus4, x + 3 * p, r3, x + 4 * p, h);
        x += 4 * p;
        Rc(Blk, x, r3, w - side, h);
    }

    static readonly Brush Panel = MakePanel();
    static Brush MakePanel() { var b = new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)); b.Freeze(); return b; }

    /// <summary>Name, format and running clock in a panel, plus a sweeping marker so motion is obvious.</summary>
    public static void TestOverlay(DrawingContext dc, double w, double h, string name, string format, DateTime now, double fps, double phase, bool showFrames = true)
    {
        double s = h / 1080.0;
        var panel = new Rect(w / 2 - 430 * s, h * 7 / 24 - 135 * s, 860 * s, 270 * s);
        dc.DrawRoundedRectangle(Panel, null, panel, 22 * s, 22 * s);

        // app logo (left) and Showstream logo (right) inside the panel; the bars stay clean
        if (AppLogo is { } logo) dc.DrawImage(logo, new Rect(panel.Left + 26 * s, panel.Top + 26 * s, 92 * s, 92 * s));
        var ssr = SsRect(0, 0, 40 * s);
        ssr.X = panel.Right - ssr.Width - 28 * s; ssr.Y = panel.Top + 52 * s;
        ShowstreamLogo(dc, ssr, black: false, opacity: 0.85);

        var title = TextGeo(string.IsNullOrWhiteSpace(name) ? "TEST SIGNAL" : name.ToUpperInvariant(), UiFont, FontWeights.Bold, 100, FontStretches.Condensed);
        DrawCentered(dc, title, Brushes.White, w / 2, panel.Top + 70 * s, 500 * s, 68 * s);
        double barW = 150 * s, barH = 7 * s;
        dc.DrawRoundedRectangle(F(new LinearGradientBrush(C(Cyan), C(Pink), 0)), null, new Rect(w / 2 - barW / 2, panel.Top + 112 * s, barW, barH), barH / 2, barH / 2);

        int frame = (int)Math.Floor(now.TimeOfDay.TotalSeconds % 1 * Math.Round(fps));
        string tc = showFrames ? $"{now:HH:mm:ss}:{frame:00}" : $"{now:HH:mm:ss}";
        var tcg = TextGeo(tc, MonoFont, FontWeights.Bold, 100);
        DrawCentered(dc, tcg, Brushes.White, w / 2, panel.Top + 168 * s, 780 * s, 56 * s);

        var fmt = TextGeo(format, UiFont, FontWeights.Normal, 100);
        DrawCentered(dc, fmt, B(200, 200, 200), w / 2, panel.Top + 228 * s, 780 * s, 26 * s);

        // sweeping marker along the bottom edge of the bars
        double mw = 60 * s, mx = (w - mw) * phase;
        dc.DrawRectangle(Brushes.White, null, new Rect(mx, h * 7 / 12 - 14 * s, mw, 14 * s));
    }

    public static string FormatText(int w, int h, int n, int d) => $"{w}×{h} · {FpsText(n, d)}";

    public static string FpsText(int n, int d)
    {
        double f = (double)n / d;
        return (Math.Abs(f - Math.Round(f)) < 0.001 ? Math.Round(f).ToString(CultureInfo.InvariantCulture) : f.ToString("0.##", CultureInfo.InvariantCulture)) + "p";
    }
}
