using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ProductionPlus;

/// <summary>A time of day as  hour : minute  AM/PM. Each part steps with its ▲▼ buttons, the mouse wheel or the arrow keys
/// (minutes in 5s), or takes typed digits; :00 :15 :30 :45 set the minutes in one click.</summary>
public sealed class TimeBox : StackPanel
{
    private int _h12 = 9, _m;
    private bool _pm, _showing;
    private readonly TextBox _hour, _min;
    private readonly Button _ampm;

    public TimeSpan Value
    {
        get => new(_h12 % 12 + (_pm ? 12 : 0), _m, 0);
        set { int h = value.Hours; _pm = h >= 12; _h12 = h % 12 == 0 ? 12 : h % 12; _m = value.Minutes; Show(); }
    }

    public TimeBox(bool quarters = true)
    {
        Orientation = Orientation.Horizontal; VerticalAlignment = VerticalAlignment.Center;
        _hour = Field("Hour (1–12)"); _min = Field("Minutes");
        _ampm = new Button { Width = 54, Height = 34, FontSize = 16, FontWeight = FontWeights.SemiBold, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Switch AM / PM" };
        _ampm.Click += (_, _) => { _pm = !_pm; Show(); };

        Children.Add(Spin(_hour, d => _h12 = (_h12 - 1 + d + 12) % 12 + 1, s => int.TryParse(s, out int h) && h is >= 1 and <= 12 ? h : null, h => _h12 = h));
        Children.Add(new TextBlock { Text = ":", FontSize = 22, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 3, 3) });
        Children.Add(Spin(_min, d => _m = d > 0 ? (_m / 5 + 1) * 5 % 60 : _m == 0 ? 55 : (_m - 1) / 5 * 5, s => int.TryParse(s, out int m) && m is >= 0 and <= 59 ? m : null, m => _m = m));
        Children.Add(_ampm);
        if (quarters)
            foreach (int q in new[] { 0, 15, 30, 45 })
            {
                var b = new Button { Content = $":{q:00}", Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(q == 0 ? 12 : 4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = $"Set the minutes to {q:00}" };
                b.Click += (_, _) => { _m = q; Show(); };
                Children.Add(b);
            }
        Show();
    }

    private static TextBox Field(string tip) => new()
    {
        Width = 46, Height = 34, FontSize = 20, MaxLength = 2, ToolTip = tip, Padding = new Thickness(0),
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
    };

    /// <summary>▲ field ▼, with the wheel and arrow keys stepping too, and typed digits kept when they make sense.</summary>
    private StackPanel Spin(TextBox box, Action<int> step, Func<string, int?> parse, Action<int> set)
    {
        void Step(int d) { step(d); Show(); box.SelectAll(); }
        Button Arrow(string t, int d) { var b = new Button { Content = t, FontSize = 9, Height = 18, Padding = new Thickness(0), Focusable = false }; b.Click += (_, _) => Step(d); return b; }
        box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsDigit);
        box.TextChanged += (_, _) => { if (!_showing && parse(box.Text) is int v) set(v); };
        box.LostKeyboardFocus += (_, _) => Show();
        box.GotKeyboardFocus += (_, _) => box.Dispatcher.BeginInvoke(box.SelectAll);
        box.PreviewMouseWheel += (_, e) => { Step(e.Delta > 0 ? 1 : -1); e.Handled = true; };
        box.PreviewKeyDown += (_, e) => { if (e.Key is Key.Up or Key.Down) { Step(e.Key == Key.Up ? 1 : -1); e.Handled = true; } };
        return new StackPanel { Width = 46, Children = { Arrow("▲", 1), box, Arrow("▼", -1) } };
    }

    private void Show()
    {
        _showing = true;
        _hour.Text = _h12.ToString();
        _min.Text = _m.ToString("00");
        _ampm.Content = _pm ? "PM" : "AM";
        _showing = false;
    }
}
