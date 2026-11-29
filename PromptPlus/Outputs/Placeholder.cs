using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PptNdi.Outputs;

/// <summary>Branded "standby" still shown on an NDI output while no script is loaded.</summary>
public static class Placeholder
{
    private static BitmapSource? _logo, _showstream;
    private static readonly object Gate = new();

    private static BitmapSource Load(string name)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.UriSource = new Uri($"pack://application:,,,/Assets/{name}", UriKind.Absolute);
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.EndInit();
        b.Freeze();
        return b;
    }

    private static (BitmapSource? logo, BitmapSource? ss) Images()
    {
        lock (Gate)
        {
            try { _logo ??= Load("promptplus_1024.png"); } catch (Exception ex) { Log.Write("Placeholder", ex); }
            try { _showstream ??= Load("showstream-white.png"); } catch (Exception ex) { Log.Write("Placeholder", ex); }
            return (_logo, _showstream);
        }
    }

    private static Color C(uint rgb, byte a = 255) => Color.FromArgb(a, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static FormattedText Text(string s, double size, Brush b, FontWeight w, string font = "Bahnschrift")
    {
        var tf = new Typeface(new FontFamily(font + ", Segoe UI"), FontStyles.Normal, w, FontStretches.SemiCondensed);
        return new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, b, 1.0);
    }

    /// <param name="title">Big label, e.g. "SPEAKER NOTES"</param>
    /// <param name="subtitle">e.g. "Waiting for PowerPoint"</param>
    /// <param name="ndiName">NDI source name shown in the corner</param>
    public static void Draw(DrawingContext dc, double w, double h, string title, string subtitle, string ndiName)
    {
        var (logo, ss) = Images();
        var full = new Rect(0, 0, w, h);

        // emerald gradient, darkened for a moody broadcast look
        var grad = new LinearGradientBrush(new GradientStopCollection
        {
            new(C(0xB8F23A), 0.0), new(C(0x14C98A), 0.45), new(C(0x0A5E86), 1.0),
        }, new Point(0, 0), new Point(1, 1));
        dc.DrawRectangle(grad, null, full);
        dc.DrawRectangle(new SolidColorBrush(C(0x06100E, 205)), null, full);

        // glow behind the logo + vignette
        var glow = new RadialGradientBrush(C(0x14C98A, 120), C(0x14C98A, 0))
        { Center = new Point(0.5, 0.36), GradientOrigin = new Point(0.5, 0.36), RadiusX = 0.38, RadiusY = 0.62 };
        dc.DrawRectangle(glow, null, full);
        var vignette = new RadialGradientBrush(C(0x000000, 0), C(0x000000, 150))
        { Center = new Point(0.5, 0.5), GradientOrigin = new Point(0.5, 0.5), RadiusX = 0.75, RadiusY = 0.85 };
        dc.DrawRectangle(vignette, null, full);

        // Prompt+ logo
        double ls = h * 0.27, ly = h * 0.12;
        if (logo != null) dc.DrawImage(logo, new Rect((w - ls) / 2, ly, ls, ls));

        // title
        var white = Brushes.White;
        var t = Text(title.ToUpperInvariant(), h * 0.085, white, FontWeights.Bold);
        double ty = ly + ls + h * 0.045;
        dc.DrawText(t, new Point((w - t.Width) / 2, ty));

        // gradient accent bar
        double bw = h * 0.16, bh = h * 0.009, by = ty + t.Height + h * 0.018;
        var bar = new LinearGradientBrush(C(0xB8F23A), C(0xFF7A1A), 0);
        dc.DrawRoundedRectangle(bar, null, new Rect((w - bw) / 2, by, bw, bh), bh / 2, bh / 2);

        // subtitle
        var dim = new SolidColorBrush(C(0xFFFFFF, 175));
        var st = Text(subtitle, h * 0.034, dim, FontWeights.Normal, "Segoe UI");
        dc.DrawText(st, new Point((w - st.Width) / 2, by + bh + h * 0.03));

        // NDI source name, top-left pill
        var nt = Text("NDI  ·  " + ndiName, h * 0.022, dim, FontWeights.SemiBold, "Segoe UI");
        double px = h * 0.04, py = h * 0.04, pad = h * 0.012;
        dc.DrawRoundedRectangle(new SolidColorBrush(C(0xFFFFFF, 22)), new Pen(new SolidColorBrush(C(0xFFFFFF, 40)), 1),
            new Rect(px, py, nt.Width + pad * 2.4, nt.Height + pad * 1.2), (nt.Height + pad * 1.2) / 2, (nt.Height + pad * 1.2) / 2);
        dc.DrawText(nt, new Point(px + pad * 1.2, py + pad * 0.6));

        // Showstream logo, bottom centre
        if (ss != null)
        {
            double sh = h * 0.075, sw = sh * ss.PixelWidth / ss.PixelHeight;
            dc.PushOpacity(0.9);
            dc.DrawImage(ss, new Rect((w - sw) / 2, h - sh - h * 0.06, sw, sh));
            dc.Pop();
        }
    }

    /// <summary>Renders a full BGRA frame (must run on an STA thread).</summary>
    public static byte[] RenderFrame(int w, int h, string title, string subtitle, string ndiName)
    {
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var dc = dv.RenderOpen()) Draw(dc, w, h, title, subtitle, ndiName);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var buf = GC.AllocateArray<byte>(w * h * 4, pinned: true);
        rtb.CopyPixels(buf, w * 4, 0);
        return buf;
    }
}
