using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PptNdi.Controls;

/// <summary>Swatch button that opens a popup with preset colours, hue/brightness sliders and a hex box.</summary>
public sealed class ColorPicker : UserControl
{
    public static readonly DependencyProperty HexProperty = DependencyProperty.Register(
        nameof(Hex), typeof(string), typeof(ColorPicker),
        new FrameworkPropertyMetadata("#FFFFFF", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((ColorPicker)d).Sync()));

    public string Hex { get => (string)GetValue(HexProperty); set => SetValue(HexProperty, value); }
    public event EventHandler? ColorChanged;

    private static readonly string[] Presets =
    {
        "#FFFFFF", "#E5E5EA", "#AEAEB2", "#636366", "#3A3A3C", "#1C1C1E", "#0B0B0D", "#000000",
        "#FFF4D6", "#FFD60A", "#FFB000", "#FF9F0A", "#FF6B35", "#FF453A", "#FF375F", "#BF5AF2",
        "#5E5CE6", "#0A84FF", "#64D2FF", "#00C7BE", "#30D158", "#A3E635", "#0B1E3F", "#102A16",
    };

    private readonly Border _swatch;
    private readonly TextBlock _label;
    private readonly Popup _popup;
    private readonly Slider _r, _g, _b;
    private readonly TextBox _hexBox;
    private readonly Border _big;
    private bool _syncing;

    public ColorPicker()
    {
        var dim = (Brush)Application.Current.Resources["Dim"];
        _swatch = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(6), BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)), BorderThickness = new Thickness(1) };
        _label = new TextBlock { Margin = new Thickness(10, 0, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5 };
        var chevron = new TextBlock { Text = "▾", Foreground = dim, Margin = new Thickness(10, 0, 0, 0) };
        var btn = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { _swatch, _label, chevron } },
            Padding = new Thickness(8, 5, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        btn.Click += (_, _) => _popup!.IsOpen = !_popup.IsOpen;

        var grid = new UniformGrid { Columns = 8, Margin = new Thickness(0, 0, 0, 12) };
        foreach (var p in Presets)
        {
            var sw = new Border
            {
                Width = 24, Height = 24, Margin = new Thickness(3), CornerRadius = new CornerRadius(6), Cursor = Cursors.Hand,
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(p)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), BorderThickness = new Thickness(1), ToolTip = p,
            };
            sw.MouseLeftButtonUp += (_, _) => SetHex(p);
            grid.Children.Add(sw);
        }

        _r = MakeSlider(); _g = MakeSlider(); _b = MakeSlider();
        _big = new Border { Height = 34, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 10), BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), BorderThickness = new Thickness(1) };
        _hexBox = new TextBox { Width = 110, FontFamily = new FontFamily("Cascadia Mono, Consolas") };
        _hexBox.LostFocus += (_, _) => TryHex(_hexBox.Text);
        _hexBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) TryHex(_hexBox.Text); };

        var panel = new StackPanel { Width = 264 };
        panel.Children.Add(_big);
        panel.Children.Add(grid);
        panel.Children.Add(Row("R", _r, Colors.IndianRed));
        panel.Children.Add(Row("G", _g, Colors.MediumSeaGreen));
        panel.Children.Add(Row("B", _b, Colors.CornflowerBlue));
        var hexRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        hexRow.Children.Add(new TextBlock { Text = "Hex", Foreground = dim, Width = 32 });
        hexRow.Children.Add(_hexBox);
        panel.Children.Add(hexRow);

        _popup = new Popup
        {
            PlacementTarget = btn, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade,
            VerticalOffset = 6,
            Child = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x26)), BorderBrush = (Brush)Application.Current.Resources["Line"],
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Child = panel,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = 0.5 },
            },
        };
        Content = new Grid { Children = { btn, _popup } };
        Sync();
    }

    private Slider MakeSlider()
    {
        var s = new Slider { Minimum = 0, Maximum = 255, Width = 190, SmallChange = 1, LargeChange = 16 };
        s.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            SetHex($"#{(byte)_r.Value:X2}{(byte)_g.Value:X2}{(byte)_b.Value:X2}");
        };
        return s;
    }

    private static FrameworkElement Row(string label, Slider s, Color c)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        sp.Children.Add(new TextBlock { Text = label, Width = 32, Foreground = new SolidColorBrush(c), FontWeight = FontWeights.Bold });
        sp.Children.Add(s);
        return sp;
    }

    private void TryHex(string text)
    {
        text = text.Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        try { ColorConverter.ConvertFromString(text); SetHex(text.ToUpperInvariant()); }
        catch { Sync(); }
    }

    private void SetHex(string hex)
    {
        if (string.Equals(hex, Hex, StringComparison.OrdinalIgnoreCase)) return;
        Hex = hex;
        ColorChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Sync()
    {
        if (_swatch == null) return;
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(Hex); } catch { c = Colors.White; }
        _syncing = true;
        var brush = new SolidColorBrush(c);
        _swatch.Background = brush; _big.Background = brush;
        _label.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _r.Value = c.R; _g.Value = c.G; _b.Value = c.B;
        if (!_hexBox.IsKeyboardFocused) _hexBox.Text = _label.Text;
        _syncing = false;
    }
}
