using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ProductionPlus;

/// <summary>The Show ready checklist for this PC: everything that applies, ticked; Apply, and Undo to put it all back.</summary>
public sealed class ShowReadyWindow : Window
{
    private readonly StackPanel _list = new(), _result = new();
    private readonly Dictionary<string, CheckBox> _boxes = new();
    private readonly Button _apply, _undo;

    private Brush Res(string k) => (Brush)FindResource(k);

    public ShowReadyWindow(Window owner)
    {
        Owner = owner; Title = "Show ready"; Width = 720; Height = 820; MinWidth = 560;
        Style = (Style)FindResource("DarkWindow"); WindowStartupLocation = WindowStartupLocation.CenterOwner; Icon = owner.Icon;
        Showstream.Theming.ThemeManager.TitleBar(this);
        var body = new StackPanel { Margin = new Thickness(26, 18, 26, 26) };
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(new TextBlock { Text = "Show ready: " + Environment.MachineName, FontSize = 24, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Bahnschrift") });
        body.Children.Add(new TextBlock { Text = "Turns off what interrupts or slows this PC during a show. Only what this PC has is listed. Untick anything you need today. "
            + "Undo puts every setting back and starts the closed apps again. Items marked admin ask Windows for permission once.",
            Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
        body.Children.Add(_list);

        _apply = new Button { Content = "Make this PC show ready", Style = (Style)FindResource("AccentButton"), Padding = new Thickness(16, 7, 16, 7) };
        _undo = new Button { Content = "Undo show ready", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(10, 0, 0, 0) };
        var all = new Button { Content = "Tick all", Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(10, 0, 0, 0) };
        _apply.Click += async (_, _) => await Apply();
        _undo.Click += async (_, _) => await Undo();
        all.Click += (_, _) => { foreach (var b in _boxes.Values) b.IsChecked = true; };
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 8), Children = { _apply, _undo, all } });
        body.Children.Add(_result);

        body.Children.Add(new TextBlock { Text = "Check by hand", Style = (Style)FindResource("Section"), Margin = new Thickness(0, 20, 0, 6) });
        foreach (var line in ShowReady.ByHand) body.Children.Add(new CheckBox { Content = new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 2, 0, 2) });

        Loaded += async (_, _) => await Load();
    }

    private async Task Load()
    {
        _list.Children.Clear(); _boxes.Clear();
        _list.Children.Add(new TextBlock { Text = "Looking at this PC…", Foreground = Res("Dim") });
        var steps = await Task.Run(ShowReady.Detect);
        _list.Children.Clear();
        foreach (var g in steps.GroupBy(s => s.Group))
        {
            _list.Children.Add(new TextBlock { Text = g.Key, Style = (Style)FindResource("Section"), Margin = new Thickness(0, 14, 0, 4) });
            foreach (var s in g)
            {
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = s.Title + (s.Admin ? "   (admin)" : ""), FontWeight = FontWeights.SemiBold });
                if (s.Note.Length > 0) text.Children.Add(new TextBlock { Text = s.Note, Foreground = Res("Dim"), TextWrapping = TextWrapping.Wrap, FontSize = 13 });
                var box = new CheckBox { IsChecked = s.Default, Content = text, Margin = new Thickness(0, 3, 0, 3) };
                _boxes[s.Id] = box; _list.Children.Add(box);
            }
        }
        ShowSaved();
    }

    private void ShowSaved()
    {
        var snap = ShowReady.Saved();
        _undo.IsEnabled = snap != null;
        _result.Children.Clear();
        if (snap == null) return;
        _result.Children.Add(new TextBlock { Text = $"Show ready since {snap.At:ddd h:mm tt}. Undo puts it all back.", Foreground = Res("Live"), FontWeight = FontWeights.SemiBold });
        foreach (var f in snap.Failed) _result.Children.Add(new TextBlock { Text = "Not done: " + f, Foreground = Res("Warn"), TextWrapping = TextWrapping.Wrap });
    }

    private async Task Apply()
    {
        var ids = _boxes.Where(b => b.Value.IsChecked == true).Select(b => b.Key).ToList();
        if (ids.Count == 0) return;
        _apply.IsEnabled = _undo.IsEnabled = false; _apply.Content = "Working…";
        try { await Task.Run(() => ShowReady.Apply(ids)); }
        catch (Exception ex) { MessageBox.Show(this, "Show ready stopped part way:\n\n" + ex.Message, "Show ready", MessageBoxButton.OK, MessageBoxImage.Warning); }
        _apply.Content = "Make this PC show ready"; _apply.IsEnabled = true;
        await Load();
    }

    private async Task Undo()
    {
        _apply.IsEnabled = _undo.IsEnabled = false; _undo.Content = "Putting it back…";
        var problems = await Task.Run(() => ShowReady.Undo());
        _undo.Content = "Undo show ready"; _apply.IsEnabled = true;
        await Load();
        if (problems.Count > 0) MessageBox.Show(this, "Mostly put back, except:\n\n" + string.Join("\n", problems), "Show ready", MessageBoxButton.OK, MessageBoxImage.Information);
        else _result.Children.Add(new TextBlock { Text = "Everything is back the way it was.", Foreground = Res("Live") });
    }
}
