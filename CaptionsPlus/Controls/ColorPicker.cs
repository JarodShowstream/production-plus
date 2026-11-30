using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CaptionsPlus.Controls;

/// <summary>
/// Colour button that opens a picker: a saturation/brightness square, a rainbow hue strip, preset swatches
/// and a hex box. Raises ColorChanged as you drag.
/// </summary>
public sealed class ColorPicker : UserControl
{
    public static readonly DependencyProperty HexProperty = DependencyProperty.Register(
        nameof(Hex), typeof(string), typeof(ColorPicker),
        new FrameworkPropertyMetadata("#FFFFFF", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((ColorPicker)d).FromHex()));

    public string Hex { get => (string)GetValue(HexProperty); set => SetValue(HexProperty, value); }
    public event RoutedEventHandler? ColorChanged;

    static readonly string[] Presets =
    {
        "#FFFFFF", "#C7C7CC", "#8E8E93", "#3A3A3C", "#000000", "#FF2A2A", "#FF8A1F", "#FFD000",
        "#2BD94A", "#00C7BE", "#0A84FF", "#5E5CE6", "#BF5AF2", "#F2306F", "#FFF4D6", "#7A1818",
    };

    const double SquareW = 220, SquareH = 160, HueH = 16;
    readonly Border _swatch;
    readonly TextBlock _label;
    readonly Popup _popup;
    readonly Rectangle _hueFill;
    readonly Canvas _square, _hueBar;
    readonly Ellipse _svKnob;
    readonly Border _hueKnob;
    readonly TextBox _hexBox;
    double _h, _s = 1, _v = 1;
    bool _syncing;

    public ColorPicker()
    {
        var dim = (Brush)Application.Current.Resources["Dim"];
        _swatch = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(6), BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), BorderThickness = new Thickness(1) };
        _label = new TextBlock { Margin = new Thickness(10, 0, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        var chevron = new TextBlock { Text = "▾", Foreground = dim, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var btn = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { _swatch, _label, chevron } },
            Padding = new Thickness(8, 5, 10, 5), HorizontalAlignment = HorizontalAlignment.Left,
        };
        btn.Click += (_, _) => _popup!.IsOpen = !_popup.IsOpen;

        // saturation (left→right) / brightness (top→bottom) square over the current hue
        _hueFill = new Rectangle { Width = SquareW, Height = SquareH };
        var white = new Rectangle { Width = SquareW, Height = SquareH, Fill = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0) };
        var black = new Rectangle { Width = SquareW, Height = SquareH, Fill = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90) };
        _svKnob = new Ellipse { Width = 14, Height = 14, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.8 } };
        _square = new Canvas { Width = SquareW, Height = SquareH, ClipToBounds = true, Cursor = Cursors.Cross, Background = Brushes.Transparent };
        _square.Children.Add(_hueFill); _square.Children.Add(white); _square.Children.Add(black); _square.Children.Add(_svKnob);
        Drag(_square, p => { _s = Math.Clamp(p.X / SquareW, 0, 1); _v = 1 - Math.Clamp(p.Y / SquareH, 0, 1); Commit(); });

        // rainbow hue strip
        var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++) rainbow.GradientStops.Add(new GradientStop(FromHsv(i * 60 % 360, 1, 1), i / 6.0));
        _hueKnob = new Border { Width = 6, Height = HueH + 4, BorderBrush = Brushes.White, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(2), IsHitTestVisible = false };
        _hueBar = new Canvas { Width = SquareW, Height = HueH, Cursor = Cursors.Hand, Margin = new Thickness(0, 10, 0, 0) };
        _hueBar.Children.Add(new Border { Width = SquareW, Height = HueH, CornerRadius = new CornerRadius(4), Background = rainbow });
        _hueBar.Children.Add(_hueKnob);
        Drag(_hueBar, p => { _h = Math.Clamp(p.X / SquareW, 0, 0.9999) * 360; Commit(); });

        var presets = new UniformGrid { Columns = 8, Margin = new Thickness(-3, 10, -3, 0) };
        foreach (var hx in Presets)
        {
            var sw = new Border
            {
                Width = 22, Height = 22, Margin = new Thickness(3), CornerRadius = new CornerRadius(5), Cursor = Cursors.Hand, ToolTip = hx,
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hx)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), BorderThickness = new Thickness(1),
            };
            sw.MouseLeftButtonUp += (_, _) => { Hex = hx; ColorChanged?.Invoke(this, new RoutedEventArgs()); };
            presets.Children.Add(sw);
        }

        _hexBox = new TextBox { Width = 110, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, FontFamily = new FontFamily("Cascadia Mono, Consolas") };
        _hexBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyHexBox(); };
        _hexBox.LostFocus += (_, _) => ApplyHexBox();

        var panel = new StackPanel { Children = { _square, _hueBar, presets, _hexBox } };
        _popup = new Popup
        {
            StaysOpen = false, Placement = PlacementMode.Bottom, PlacementTarget = btn, AllowsTransparency = true,
            Child = new Border
            {
                Background = (Brush)Application.Current.Resources["CardHi"], BorderBrush = (Brush)Application.Current.Resources["Line"],
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Margin = new Thickness(0, 4, 0, 0),
                Child = panel,
            },
        };
        Content = new Grid { Children = { btn, _popup } };
        FromHex();
    }

    static void Drag(Canvas c, Action<Point> set)
    {
        c.MouseLeftButtonDown += (_, e) => { c.CaptureMouse(); set(e.GetPosition(c)); e.Handled = true; };
        c.MouseMove += (_, e) => { if (c.IsMouseCaptured) set(e.GetPosition(c)); };
        c.MouseLeftButtonUp += (_, _) => c.ReleaseMouseCapture();
    }

    void ApplyHexBox()
    {
        var t = _hexBox.Text.Trim();
        if (!t.StartsWith('#')) t = "#" + t;
        try { ColorConverter.ConvertFromString(t); } catch { _hexBox.Text = Hex; return; }
        if (!string.Equals(t, Hex, StringComparison.OrdinalIgnoreCase)) { Hex = t.ToUpperInvariant(); ColorChanged?.Invoke(this, new RoutedEventArgs()); }
    }

    void Commit()
    {
        var c = FromHsv(_h, _s, _v);
        _syncing = true;
        Hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _syncing = false;
        Draw();
        ColorChanged?.Invoke(this, new RoutedEventArgs());
    }

    void FromHex()
    {
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(Hex); } catch { c = Colors.White; }
        if (!_syncing) (_h, _s, _v) = ToHsv(c);
        Draw();
    }

    void Draw()
    {
        if (_square == null) return;
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(Hex); } catch { c = Colors.White; }
        _swatch.Background = new SolidColorBrush(c);
        _label.Text = Hex.ToUpperInvariant();
        _hexBox.Text = Hex.ToUpperInvariant();
        _hueFill.Fill = new SolidColorBrush(FromHsv(_h, 1, 1));
        Canvas.SetLeft(_svKnob, _s * SquareW - 7); Canvas.SetTop(_svKnob, (1 - _v) * SquareH - 7);
        Canvas.SetLeft(_hueKnob, _h / 360 * SquareW - 3); Canvas.SetTop(_hueKnob, -2);
    }

    static Color FromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x),
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    static (double h, double s, double v) ToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = d == 0 ? 0 : max == r ? 60 * ((g - b) / d % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
        return (h, max == 0 ? 0 : d / max, max);
    }
}
