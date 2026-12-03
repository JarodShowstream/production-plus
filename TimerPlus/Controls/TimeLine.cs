using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TimerPlus.Controls;

/// <summary>
/// The speaker timer as a bar: green, yellow and red zones, with a marker at the time left. Drag the marker to change
/// the time left. Only the marker can be grabbed and it applies on release, so a stray click never moves a running timer.
/// </summary>
public sealed class TimeLine : FrameworkElement
{
    private double _set, _left, _warn, _danger, _start;
    private Color _green, _yellow, _red;
    private double? _drag;      // seconds left while dragging
    private const double Grab = 16, Pad = 8;

    public event Action<double>? Moved;
    public Func<long, string> Format = s => s.ToString();

    public TimeLine() { Height = 82; LostMouseCapture += (_, _) => { _drag = null; InvalidateVisual(); }; }

    public void Update(double set, double left, double warn, double danger, Color green, Color yellow, Color red)
    {
        // redraw only when the marker would visibly move
        if (set == _set && warn == _warn && danger == _danger && green == _green && yellow == _yellow && red == _red && Math.Abs(X(left) - X(_left)) < 0.5 && Math.Max(set, left) == Span) { return; }
        (_set, _left, _warn, _danger, _green, _yellow, _red) = (set, left, warn, danger, green, yellow, red);
        InvalidateVisual();
    }

    private double Span => Math.Max(1, Math.Max(_set, _left));
    private double X(double left) => Pad + (1 - Math.Clamp(left / Span, 0, 1)) * Math.Max(1, ActualWidth - 2 * Pad);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, right = w - Pad;
        if (w < 40) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));   // so the mouse is seen everywhere
        double now = X(_drag ?? _left), yellowX = X(_warn), redX = Math.Max(yellowX, X(_danger));
        void Zone(double a, double b, Color c) { if (b > a) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb((byte)(c.R * .72), (byte)(c.G * .72), (byte)(c.B * .72))), null, new Rect(a, 8, b - a, 36)); }
        Zone(Pad, yellowX, _green); Zone(yellowX, redX, _yellow); Zone(redX, right, _red);
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(190, 10, 10, 12)), null, new Rect(Pad, 8, Math.Max(0, now - Pad), 36));   // used up
        var dim = (Brush)FindResource("Dim");
        for (int i = 1; i < 10; i++) dc.DrawRectangle(dim, null, new Rect(Pad + i * (w - 2 * Pad) / 10 - 1, 50, 2, i == 5 ? 10 : 6));
        dc.DrawRectangle((Brush)FindResource(_drag == null ? "Text" : "Accent"), null, new Rect(now - 4, 2, 8, 48));

        FormattedText T(string s, Brush b) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Bahnschrift"), 14, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(T(Format((long)Math.Ceiling(Span)), dim), new Point(Pad, 62));
        var zero = T(Format(0), dim); dc.DrawText(zero, new Point(right - zero.Width, 62));
        var mid = _drag is { } d ? T($"Let go for {Format((long)d)} left", (Brush)FindResource("Text")) : T("Drag the marker to change the time left", dim);
        dc.DrawText(mid, new Point((w - mid.Width) / 2, 62));
    }

    private bool OnMarker(MouseEventArgs e) => Math.Abs(e.GetPosition(this).X - X(_left)) < Grab && e.GetPosition(this).Y < 54;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Cursor = _drag != null || OnMarker(e) ? Cursors.SizeWE : null;
        if (_drag == null) return;
        double f = Math.Clamp((e.GetPosition(this).X - Pad) / Math.Max(1, ActualWidth - 2 * Pad), 0, 1);
        double step = Span > 1800 ? 30 : Span > 300 ? 5 : 1;
        _drag = Math.Round((1 - f) * Span / step) * step;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!OnMarker(e) || !CaptureMouse()) return;
        _drag = Math.Max(0, Math.Ceiling(_left)); _start = e.GetPosition(this).X;
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag is not { } d) return;
        bool moved = Math.Abs(e.GetPosition(this).X - _start) > 3;
        ReleaseMouseCapture();          // clears _drag
        if (moved) Moved?.Invoke(d);
    }
}
