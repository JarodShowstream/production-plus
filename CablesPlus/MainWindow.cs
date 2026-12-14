using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;

namespace CablesPlus;

/// <summary>One window: every cable's sample rate, name and icon, a rate to set them all to, and the repairs.</summary>
public sealed class MainWindow : Window
{
    readonly StackPanel _cables = new(), _strays = new();
    readonly Border _strayCard;
    readonly ComboBox _rate = new() { Width = 130, Margin = new Thickness(0, 0, 10, 0) };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    List<Endpoint> _eps = new();

    public MainWindow()
    {
        Title = "Cables+"; Width = 760; Height = 820; MinWidth = 600;
        Style = (Style)FindResource("DarkWindow");
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/cablesplus.ico"));
        foreach (var r in Cables.Rates) _rate.Items.Add(new ComboBoxItem { Content = $"{r / 1000.0:0.#} kHz", Tag = r });
        _rate.SelectedIndex = 1;

        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(Header());

        var rateRow = new StackPanel { Orientation = Orientation.Horizontal };
        rateRow.Children.Add(new TextBlock { Text = "Sample rate", Style = (Style)FindResource("Label") });
        rateRow.Children.Add(_rate);
        rateRow.Children.Add(Btn("Set all cables", SetAll, accent: true));
        root.Children.Add(Card("Sample rate", rateRow, "Sets both sides of every cable. Apps using a cable lose its sound for a moment, so do it before the show. Bit depth and channels stay as they are."));

        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(Btn("Fix names and icons", FixNames));
        actions.Children.Add(Btn("Restart cable drivers", RestartDrivers));
        actions.Children.Add(Btn("Refresh", () => { Refresh(); return true; }));
        var cablesBody = new StackPanel(); cablesBody.Children.Add(_cables); cablesBody.Children.Add(actions);
        root.Children.Add(Card("Cables", cablesBody, null));

        var strayBody = new StackPanel(); strayBody.Children.Add(_strays);
        var strayBtns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        strayBtns.Children.Add(Btn("Rename them", RenameStrays));
        strayBody.Children.Add(strayBtns);
        _strayCard = Card("Cable names on other devices", strayBody, "These aren't cables: Windows gave a cable's name to other sound hardware, so apps can mix them up. Renaming gives each one the plain name Windows uses for that kind of connection (you can rename it again in Windows Sound settings).");
        root.Children.Add(_strayCard);
        root.Children.Add(_status);
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += (_, _) => { Refresh(); _rate.SelectionChanged += (_, _) => Refresh(); };
    }

    /// <summary>The suite's header: logo, name and tagline; theme, settings and the Showstream mark on the right.</summary>
    FrameworkElement Header()
    {
        var h = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var logo = new Image { Source = new BitmapImage(new Uri("pack://application:,,,/Assets/cablesplus_256.png")), Width = 44, Height = 44, Margin = new Thickness(0, 0, 14, 0) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        DockPanel.SetDock(logo, Dock.Left); h.Children.Add(logo);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(new Showstream.Theming.SettingsMenu { App = "Cables+", Folder = "CablesPlus" });
        right.Children.Add(new Showstream.Theming.ThemeToggle());
        var mark = new System.Windows.Shapes.Rectangle { Width = 59.7, Height = 22, Opacity = 0.55, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            OpacityMask = new ImageBrush(new BitmapImage(new Uri("pack://application:,,,/Assets/showstream-white.png"))) { Stretch = Stretch.Uniform } };
        mark.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Text");
        right.Children.Add(mark);
        DockPanel.SetDock(right, Dock.Right); h.Children.Add(right);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "Cables+", Style = (Style)FindResource("H1"), FontSize = 30 });
        title.Children.Add(new TextBlock { Text = "One sample rate, the right names and icons for your VB-Audio cables", Foreground = Res("Dim"), FontSize = 12 });
        h.Children.Add(title);
        return h;
    }

    void Refresh()
    {
        try { _eps = Cables.Scan(); } catch (Exception ex) { Say("Couldn't read the sound devices: " + ex.Message, "Bad"); return; }
        _cables.Children.Clear();
        foreach (var l in Cables.Order)
        {
            var sides = _eps.Where(e => e.Letter == l && e.State == DeviceState.Active).ToList();
            _cables.Children.Add(CableRow(l, sides));
        }
        var strays = _eps.Where(e => !e.IsCable).ToList();
        _strays.Children.Clear();
        foreach (var e in strays)
            _strays.Children.Add(new TextBlock { Text = $"{e.Name}  on  {(e.Adapter == "" ? "unknown hardware" : e.Adapter)}  →  {Plain(e)}{(e.State == DeviceState.Active ? "" : "  (unplugged)")}", Foreground = Res(e.State == DeviceState.Active ? "Warn" : "Dim"), Margin = new Thickness(0, 2, 0, 2), TextTrimming = TextTrimming.CharacterEllipsis });
        _strayCard.Visibility = strays.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    FrameworkElement CableRow(string letter, List<Endpoint> sides)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        var pin = Path.Combine(AppContext.BaseDirectory, "Pins", $"cable_{letter.ToLowerInvariant()}_in.ico");
        if (File.Exists(pin)) DockPanel.SetDock(row.Children[row.Children.Add(new Image { Source = new BitmapImage(new Uri(pin)), Width = 32, Height = 32, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Top })], Dock.Left);
        if (Cables.VbPanel(letter) is string panel)
        {
            var b = Btn("VB panel", () => { Process.Start(new ProcessStartInfo(panel) { UseShellExecute = true }); return true; });
            b.ToolTip = "VB-Audio's own settings for this cable (its internal sample rate and latency)"; b.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(b, Dock.Right); row.Children.Add(b);
        }
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = letter == "M" ? "Cable" : $"Cable {letter}", FontWeight = FontWeights.SemiBold });
        if (sides.Count == 0) text.Children.Add(new TextBlock { Text = "Not installed (or its driver is off)", Foreground = Res("Dim") });
        int want = (int)((ComboBoxItem)_rate.SelectedItem).Tag;
        foreach (var e in sides)
        {
            var problems = new List<string>();
            if (!e.NameOk) problems.Add($"named \"{e.Name}\"");
            if (!e.IconOk) problems.Add("icon to update");
            string line = $"{(e.IsInput ? "Input " : "Output")}  {e.Rate / 1000.0:0.#} kHz, {e.Bits}-bit, {e.Channels} ch" + (problems.Count > 0 ? "   ·   " + string.Join(", ", problems) : "");
            bool bad = problems.Count > 0 || e.Rate != want;
            text.Children.Add(new TextBlock { Text = line, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Foreground = Res(bad ? "Warn" : "Dim"), TextTrimming = TextTrimming.CharacterEllipsis });
        }
        row.Children.Add(text);
        return row;
    }

    bool SetAll()
    {
        int rate = (int)((ComboBoxItem)_rate.SelectedItem).Tag;
        var todo = _eps.Where(e => e.IsCable && e.State == DeviceState.Active && e.Rate != rate).ToList();
        if (todo.Count == 0) { Say($"Every cable is already at {rate / 1000.0:0.#} kHz.", "Live"); return true; }
        if (!Ask($"Set {todo.Count} cable side{(todo.Count == 1 ? "" : "s")} to {rate / 1000.0:0.#} kHz?\n\nApps using those cables lose their sound for a moment.")) return false;
        return Run(todo, e => Cables.SetRate(e, rate), $"{rate / 1000.0:0.#} kHz");
    }

    bool FixNames()
    {
        var todo = _eps.Where(e => e.IsCable && (!e.NameOk || !e.IconOk)).ToList();
        if (todo.Count == 0) { Say("Every cable's name and icon is right.", "Live"); return true; }
        var renames = todo.Where(e => !e.NameOk).ToList();
        string msg = renames.Count == 0 ? $"Put back the icons of {todo.Count} cable side{(todo.Count == 1 ? "" : "s")}?"
            : "Rename:\n" + string.Join("\n", renames.Select(e => $"  {e.Name}  →  {e.WantName}")) +
              "\n\nvMix, Zoom and other apps that saved the old name will need the cable picked again, once.";
        if (!Ask(msg)) return false;
        return Run(todo, Cables.FixNameAndIcon, "names and icons");
    }

    bool RestartDrivers()
    {
        var drivers = Cables.Drivers(_eps);
        if (drivers.Count == 0) { Say("No cable drivers found.", "Bad"); return false; }
        if (!Ask($"Restart the drivers for cables {string.Join(", ", Cables.Order.Where(drivers.ContainsKey))}?\n\nAll sound through the cables stops for a few seconds. Some apps (vMix, Zoom) may need the cable picked again afterwards.")) return false;
        var failed = new List<string>();
        bool reboot = false;
        foreach (var (l, inst) in drivers)
            try { reboot |= Cables.PnpUtil($"/restart-device \"{inst}\"").Contains("reboot", StringComparison.OrdinalIgnoreCase); } catch (Exception ex) { failed.Add($"Cable {l}: {ex.Message}"); }
        // a driver restart resets the endpoint icons (seen on VB-Cable C), so put the pins straight back
        foreach (var e in Cables.Scan().Where(e => e.IsCable && e.State == DeviceState.Active && e.NameOk && !e.IconOk))
            try { Cables.FixNameAndIcon(e); } catch (Exception ex) { failed.Add($"{e.Name} icon: {ex.Message}"); }
        Refresh();
        if (failed.Count > 0) Say("Not done: " + string.Join("; ", failed), "Bad");
        else if (reboot) Say("Windows needs a restart to finish restarting the cable drivers (an app is probably still using a cable). Close apps using the cables and try again, or restart Windows.", "Warn");
        else Say("Cable drivers restarted.", "Live");
        return failed.Count == 0;
    }

    static string Plain(Endpoint e) { try { return Cables.PlainName(e); } catch { return "?"; } }

    bool RenameStrays()
    {
        var todo = _eps.Where(e => !e.IsCable).ToList();
        if (todo.Count == 0) { Say("No other devices have a cable's name.", "Live"); return true; }
        if (!Ask("Rename these sound devices?\n\n" + string.Join("\n", todo.Select(e => $"  {e.Name}  on  {e.Adapter}  →  {Plain(e)}")) +
                 "\n\nApps that saved one of these by its old name may need it picked again.")) return false;
        return Run(todo, e => Cables.Rename(e, Cables.PlainName(e)), "renamed");
    }

    bool Run(List<Endpoint> todo, Action<Endpoint> act, string what)
    {
        var failed = new List<string>();
        foreach (var e in todo)
            try { act(e); } catch (Exception ex) { failed.Add($"{e.Name}: {ex.Message}"); }
        Refresh();
        Say(failed.Count == 0 ? $"Done: {what}." : $"{todo.Count - failed.Count} of {todo.Count} done. Not done: " + string.Join("; ", failed), failed.Count == 0 ? "Live" : "Bad");
        return failed.Count == 0;
    }

    bool Ask(string msg) => MessageBox.Show(this, msg, "Cables+", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    void Say(string msg, string colour) { _status.Text = msg; _status.Foreground = Res(colour); }
    Brush Res(string key) => (Brush)FindResource(key);

    Button Btn(string text, Func<bool> act, bool accent = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6) };
        if (accent) b.Style = (Style)FindResource("AccentButton");
        b.Click += (_, _) => { try { act(); } catch (Exception ex) { Say(ex.Message, "Bad"); } };
        return b;
    }

    Border Card(string title, UIElement body, string? hint)
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Section"), Margin = new Thickness(0, 0, 0, 10) });
        s.Children.Add(body);
        if (hint != null) s.Children.Add(new TextBlock { Text = hint, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 10, 0, 0) });
        return new Border { Style = (Style)FindResource("CardStyle"), Child = s, Margin = new Thickness(0, 0, 0, 12) };
    }
}
