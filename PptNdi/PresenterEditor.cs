using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PptNdi;

/// <summary>
/// Layout editor for the presenter view feed: a 1920x1080 frame with the Current, Next and Notes boxes. Drag a box to move it,
/// drag its corner to resize it. Everything snaps to 10 px and stays inside the frame. Changed is raised when a drag ends.
/// </summary>
public sealed class PresenterEditor : StackPanel
{
    private readonly Canvas _frame = new() { Width = 1920, Height = 1080, Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0B, 0x0E)), ClipToBounds = true };
    private readonly Dictionary<string, Border> _boxes = new();
    private readonly Slider _size = new() { Minimum = 16, Maximum = 80, Width = 260, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _sizeText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private Settings _s;
    private bool _loading;
    public event Action? Changed;

    static readonly (string id, string label, string color)[] Kinds = { ("Current", "CURRENT", "#F2306F"), ("Next", "NEXT", "#3B9BFF"), ("Notes", "NOTES", "#8A8F98") };

    public PresenterEditor(Settings s)
    {
        _s = s;
        Children.Add(new TextBlock { Text = "Presenter view layout", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        Children.Add(new TextBlock { Text = "One 1920x1080 NDI feed with the current slide, the next slide and the notes. Drag a box to move it; drag its bottom-right corner to resize it. "
            + "The slides keep their shape inside their boxes. Changes go out live.", TextWrapping = TextWrapping.Wrap, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 10) });
        foreach (var (id, label, color) in Kinds) _frame.Children.Add(_boxes[id] = MakeBox(id, label, color));
        Children.Add(new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left,
            Child = new Viewbox { Width = 760, Child = _frame } });
        _size.ValueChanged += (_, _) => { _sizeText.Text = $"{Math.Round(_size.Value)} px"; if (!_loading) { _s.PresenterNotesSize = Math.Round(_size.Value); Changed?.Invoke(); } };
        var reset = new Button { Content = "Reset layout", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(24, 0, 0, 0) };
        reset.Click += (_, _) => { var d = new Settings(); _s.PresenterCurrent = d.PresenterCurrent; _s.PresenterNext = d.PresenterNext; _s.PresenterNotes = d.PresenterNotes; _s.PresenterNotesSize = d.PresenterNotesSize; Load(_s); Changed?.Invoke(); };
        Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0),
            Children = { new TextBlock { Text = "Notes text size", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) }, _size, _sizeText, reset } });
        Load(s);
    }

    public void Load(Settings s)
    {
        _loading = true; _s = s;
        foreach (var (id, _, _) in Kinds) Place(_boxes[id], Get(id));
        _size.Value = s.PresenterNotesSize;
        _sizeText.Text = $"{Math.Round(s.PresenterNotesSize)} px";
        _loading = false;
    }

    private double[] Get(string id) => id switch { "Current" => _s.PresenterCurrent, "Next" => _s.PresenterNext, _ => _s.PresenterNotes };
    private void Set(string id, double[] r) { if (id == "Current") _s.PresenterCurrent = r; else if (id == "Next") _s.PresenterNext = r; else _s.PresenterNotes = r; }

    private static void Place(Border b, double[] r) { Canvas.SetLeft(b, r[0]); Canvas.SetTop(b, r[1]); b.Width = r[2]; b.Height = r[3]; }

    /// <summary>Snap to 10 px, at least 160x90, inside the frame.</summary>
    public static double[] Tidy(double x, double y, double w, double h)
    {
        static double S(double v) => Math.Round(v / 10) * 10;
        w = Math.Clamp(S(w), 160, 1920); h = Math.Clamp(S(h), 90, 1080);
        x = Math.Clamp(S(x), 0, 1920 - w); y = Math.Clamp(S(y), 0, 1080 - h);
        return new[] { x, y, w, h };
    }

    private Border MakeBox(string id, string label, string color)
    {
        var c = (Color)ColorConverter.ConvertFromString(color);
        var look = new FrameworkElementFactory(typeof(Border));
        look.SetValue(Border.BackgroundProperty, new SolidColorBrush(c));   // before the template is used: it seals then
        var grip = new Thumb { Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Cursor = Cursors.SizeNWSE,
            Template = new ControlTemplate(typeof(Thumb)) { VisualTree = look } };
        var box = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x55, c.R, c.G, c.B)), BorderBrush = new SolidColorBrush(c), BorderThickness = new Thickness(4), Cursor = Cursors.SizeAll,
            Child = new Grid { Children = { new TextBlock { Text = label, FontSize = 56, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(18, 10, 0, 0) }, grip } },
        };
        // resize from the corner
        grip.DragDelta += (_, e) => { var r = Get(id); var t = Tidy(r[0], r[1], r[2] + e.HorizontalChange, r[3] + e.VerticalChange); Set(id, t); Place(box, t); e.Handled = true; };
        grip.DragCompleted += (_, _) => Changed?.Invoke();
        // move by dragging the box
        Point? start = null; double[]? from = null;
        box.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is DependencyObject d && IsIn(d, grip)) return; start = e.GetPosition(_frame); from = Get(id); box.CaptureMouse(); e.Handled = true; };
        box.MouseMove += (_, e) =>
        {
            if (start is not { } s0 || from == null) return;
            var p = e.GetPosition(_frame);
            var t = Tidy(from[0] + p.X - s0.X, from[1] + p.Y - s0.Y, from[2], from[3]);
            Set(id, t); Place(box, t);
        };
        box.MouseLeftButtonUp += (_, _) => { if (start == null) return; start = null; box.ReleaseMouseCapture(); Changed?.Invoke(); };
        return box;
    }

    private static bool IsIn(DependencyObject d, DependencyObject parent)
    {
        for (var x = d; x != null; x = VisualTreeHelper.GetParent(x)) if (x == parent) return true;
        return false;
    }
}
