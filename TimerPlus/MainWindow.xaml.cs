using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TimerPlus.Controls;
using TimerPlus.Remote;

namespace TimerPlus;

public partial class MainWindow : Window
{
    private readonly Settings _s = Settings.Load();
    private readonly ClockEngine _engine;
    private readonly OutputManager _out;
    private RemoteServer? _remote;
    private int _remotePort;
    private bool _loading = true;
    private readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _slow = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _apply = new() { Interval = TimeSpan.FromMilliseconds(250) };

    /// <summary>A clock in the right-hand column.</summary>
    private sealed class Tile
    {
        public required ClockConfig Cfg;
        public required Border Frame;
        public required TextBlock Time, Name, Status;
        public required Button Ndi;
        public Button? Run;
        public string Shown = "";
    }
    private readonly List<Tile> _tiles = new();

    private static readonly string[] Fonts = { "Bahnschrift SemiBold", "Bahnschrift", "Segoe UI Semibold", "Segoe UI Bold", "Arial Bold", "Consolas Bold", "Cascadia Mono SemiBold" };

    public MainWindow()
    {
        InitializeComponent();
        _engine = new ClockEngine(_s);
        ResumeAfterCrash();
        _out = new OutputManager(_engine, _s);
        _out.FrameRendered += (kind, bmp) => { if (kind == ClockKind.Timer) Dispatcher.BeginInvoke(() => MainPreview.Source = bmp); };
        _out.Ticked += () => _remote?.Refresh();

        foreach (var f in Fonts) FontBox.Items.Add(new ComboBoxItem { Content = f, Tag = f, FontFamily = new FontFamily(f.Replace(" SemiBold", "").Replace(" Semibold", "").Replace(" Bold", "")) });
        Line.Format = s => _engine.Fmt(s);
        Line.Moved += left => _engine.SetRemaining(ClockKind.Timer, left);
        BuildTiles();
        BuildAdjust();
        LoadUi();
        BuildPresets();
        _loading = false;

        _ui.Tick += (_, _) => UpdateReadout();
        _ui.Start();
        _slow.Tick += (_, _) => UpdateStatus();
        _slow.Start();
        _apply.Tick += (_, _) => { _apply.Stop(); ApplyNow(); };
        StartRemote();
        UpdateStatus();
        PreviewKeyDown += Window_PreviewKeyDown;
        Loaded += async (_, _) => { try { await CompRefresh(); } catch { } };
        SourceInitialized += (_, _) => DarkTitleBar();
        Closing += (_, _) => { Keyboard.ClearFocus(); if (_apply.IsEnabled) { _apply.Stop(); ApplyNow(); } _s.Save(); _out.Dispose(); _ = _remote?.DisposeAsync(); try { File.Delete(LivePath); } catch { } };
    }

    // ------------------------------------------------------------ crash resume
    // the timers are saved on every change; a normal close deletes the file, so it is only there after a crash
    // (or the agent restarting Timer+), and then the timers carry on as if Timer+ had never stopped.
    private static string LivePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TimerPlus", "live.json");

    private void ResumeAfterCrash()
    {
        try
        {
            if (File.Exists(LivePath) && DateTime.Now - File.GetLastWriteTime(LivePath) < TimeSpan.FromHours(12))
                _engine.Resume(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, ClockEngine.LiveRun>>(File.ReadAllText(LivePath)) ?? new());
        }
        catch { }
        _engine.Changed += SaveLive;
        SaveLive();
    }

    private void SaveLive()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(LivePath)!); File.WriteAllText(LivePath, System.Text.Json.JsonSerializer.Serialize(_engine.Live())); } catch { }
    }

    // ===================================================================== the other clocks
    // the clocks are monitors: black in the light theme too
    private static Brush Solid(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    private static readonly Brush TileText = Solid("#F2F2F7"), TileDim = Solid("#B4B4BE"), TileCtl = Solid("#26262C"), TileOff = Solid("#2A2A31"), OnAccent = Solid("#0E0E11");

    private void BuildTiles()
    {
        Tiles.Children.Clear(); _tiles.Clear();
        foreach (var cfg in _s.Clocks.Where(c => c.Kind != ClockKind.Timer)) BuildTile(cfg);
        UpdateReadout(); UpdateStatus();
    }

    private static Button TileButton(string text, string tip, Action click)
    {
        var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(4, 0, 0, 0), Background = TileCtl, Foreground = TileText };
        b.Click += (_, _) => click();
        return b;
    }

    private void BuildTile(ClockConfig cfg)
    {
        string id = cfg.Kind;
        var time = new TextBlock { FontFamily = new FontFamily("Bahnschrift"), FontWeight = FontWeights.SemiBold, FontSize = 60, TextAlignment = TextAlignment.Right };
        System.Windows.Documents.Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
        var view = new Viewbox { Child = time, Height = id == ClockKind.Production ? 124 : 68, Margin = new Thickness(10, 8, 10, 4) };
        var name = new TextBlock { FontFamily = new FontFamily("Bahnschrift"), FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = TileText, TextTrimming = TextTrimming.CharacterEllipsis };
        var status = new TextBlock { Foreground = TileDim, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button? run = null;
        if (cfg.Mode is TimerMode.Down or TimerMode.Up)
        {
            run = TileButton("Start", "Start or pause this timer", () => _engine.Toggle(id));
            run.MinWidth = 62;
            buttons.Children.Add(run);
            buttons.Children.Add(TileButton("Reset", cfg.Mode == TimerMode.Up ? "Back to 0" : "Back to the set time", () => _engine.Reset(id)));
        }
        var ndi = TileButton("", "Switch this clock's NDI output on or off", () => { cfg.Enabled = !cfg.Enabled; ApplyNow(); });
        ndi.MinWidth = 66;
        buttons.Children.Add(ndi);
        buttons.Children.Add(TileButton("Edit", "Change this clock", () => Edit(cfg)));
        DockPanel.SetDock(buttons, Dock.Right);
        var bar = new DockPanel { Margin = new Thickness(10, 0, 6, 6) };
        bar.Children.Add(buttons);
        bar.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, status } });
        var frame = new Border { Background = Brushes.Black, BorderThickness = new Thickness(3), Margin = new Thickness(0, 0, 0, 4), Child = new StackPanel { Children = { view, bar } } };
        Tiles.Children.Add(frame);
        _tiles.Add(new Tile { Cfg = cfg, Frame = frame, Time = time, Name = name, Status = status, Ndi = ndi, Run = run });
    }

    private void ShowNdi(Button b, bool on)
    {
        b.Content = on ? "NDI on" : "NDI off";
        b.Background = on ? (Brush)FindResource("Accent") : TileCtl;
        b.Foreground = on ? OnAccent : TileText;
    }

    private void AddTimer_Click(object sender, RoutedEventArgs e)
    {
        var t = _s.AddTimer(TimerMode.Down, "New timer");
        ApplyNow(); Edit(t);
    }

    private void SpeakerEdit_Click(object sender, RoutedEventArgs e) { Tabs.SelectedItem = ClocksTab; Edit(_s.Find(ClockKind.Timer)!); }
    private void MainNdi_Click(object sender, RoutedEventArgs e) { var c = _s.Find(ClockKind.Timer)!; c.Enabled = !c.Enabled; ApplyNow(); }

    private void CloseEdit() { Keyboard.ClearFocus(); EditView.Visibility = Visibility.Collapsed; TilesView.Visibility = Visibility.Visible; BuildTiles(); }

    /// <summary>The settings of one clock, in place of the list. Everything applies as it is changed.</summary>
    private void Edit(ClockConfig cfg)
    {
        Keyboard.ClearFocus();      // commits a box still being typed in
        EditPanel.Children.Clear();
        TilesView.Visibility = Visibility.Collapsed; EditView.Visibility = Visibility.Visible;

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var done = new Button { Content = "Done", Style = (Style)FindResource("AccentButton"), Padding = new Thickness(22, 8, 22, 8) };
        done.Click += (_, _) => CloseEdit();
        DockPanel.SetDock(done, Dock.Right);
        head.Children.Add(done);
        var title = new TextBlock { Text = cfg.Display, Style = (Style)FindResource("H1"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 8, 0) };
        head.Children.Add(title);
        EditPanel.Children.Add(head);

        StackPanel Card() { var p = new StackPanel(); EditPanel.Children.Add(new Border { Style = (Style)FindResource("CardStyle"), Padding = new Thickness(14, 8, 14, 10), Child = p }); return p; }
        void Row(Panel to, string label, FrameworkElement el)
        {
            var g = new Grid { MinHeight = 42 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) }); g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Label") });
            el.VerticalAlignment = VerticalAlignment.Center; el.Margin = new Thickness(0, 3, 0, 3); Grid.SetColumn(el, 1); g.Children.Add(el);
            to.Children.Add(g);
        }
        void Hint(Panel to, string text) => to.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 2, 0, 6) });
        // live: on every change. Otherwise when Enter is pressed or the box is left, so half-typed names never become NDI sources.
        TextBox Box(string value, Func<string, bool> set, bool live = false)
        {
            var tb = new TextBox { Text = value };
            void Commit() { if (set(tb.Text.Trim())) { tb.ClearValue(BorderBrushProperty); Any_Changed(tb, new RoutedEventArgs()); } else tb.BorderBrush = (Brush)FindResource("Bad"); }
            if (live) tb.TextChanged += (_, _) => Commit();
            else
            {
                string last = value;
                void Once() { if (tb.Text != last) { last = tb.Text; Commit(); } }
                tb.LostKeyboardFocus += (_, _) => Once();
                tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Once(); e.Handled = true; } };
            }
            return tb;
        }
        CheckBox Check(string text, bool on, Action<bool> set)
        {
            var c = new CheckBox { Content = text, IsChecked = on };
            void Flip(object o, RoutedEventArgs e) { set(c.IsChecked == true); Any_Changed(o, e); }
            c.Checked += Flip; c.Unchecked += Flip;
            return c;
        }
        bool Minutes(string t, Action<double> set) { if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) || m < 0) return false; set(m); return true; }

        TextBox ndiName = null!;
        var top = Card();
        if (cfg.Custom)
            Row(top, "Name", Box(cfg.Name, t =>
            {
                if (t.Length == 0) return false;
                bool follows = cfg.NdiName == "Timer+ " + cfg.Name;     // not renamed by hand: keep it in step
                cfg.Name = t; title.Text = t;
                if (follows) ndiName.Text = cfg.NdiName = UniqueNdi("Timer+ " + t, cfg);
                return true;
            }));
        Row(top, "Label", Box(cfg.Title, t => { cfg.Title = t; return true; }, live: true));
        Hint(top, "The label is drawn above the time in the NDI picture. Leave it empty for none.");
        ndiName = Box(cfg.NdiName, t => { if (t.Length == 0 || UniqueNdi(t, cfg) != t) return false; cfg.NdiName = t; return true; });
        Row(top, "NDI name", ndiName);
        top.Children.Add(Check("Send over NDI", cfg.Enabled, on => cfg.Enabled = on));

        if (cfg.Kind == ClockKind.Timer)
        {
            Row(top, "Preset buttons", Box(_s.Presets, t => { _s.Presets = t; BuildPresets(); return true; }));
            Hint(top, "Minutes, separated by commas. The colours are under Colours.");
        }
        if (cfg.Kind == ClockKind.TimeOfDay)
        {
            top.Children.Add(Check("24-hour", _s.Use24h, on => _s.Use24h = on));
            top.Children.Add(Check("Seconds", _s.TodSeconds, on => _s.TodSeconds = on));
        }
        if (cfg.Kind == ClockKind.Production)
            Hint(top, _s.First(TimerMode.Up) is { } up ? $"Shows the time of day, the speaker timer and, as elapsed, {up.Name}." : "Shows the time of day and the speaker timer. Add a count-up timer to show elapsed time too.");
        if (!cfg.Custom) return;

        // ---- how it counts
        EditPanel.Children.Add(new TextBlock { Text = "Counting", Style = (Style)FindResource("Section") });
        var count = Card();
        var mode = new ComboBox();
        foreach (var (tag, text) in new[] { (TimerMode.Down, "Down"), (TimerMode.Up, "Up"), (TimerMode.ToTime, "Down to a time of day") }) mode.Items.Add(new ComboBoxItem { Tag = tag, Content = text });
        Select(mode, cfg.Mode);
        mode.SelectionChanged += (_, _) => { cfg.Mode = TagOf(mode); ApplyNow(); Edit(cfg); };
        Row(count, "Direction", mode);
        if (cfg.Mode == TimerMode.ToTime)
        {
            Row(count, "Time", Box(ClockEngine.ShortTime(cfg.Target), t => _engine.SetTarget(cfg.Kind, t), live: true));
            Hint(count, "19:30 or 7:30 PM. It holds at 00:00.");
        }
        else
        {
            bool isUp = cfg.Mode == TimerMode.Up;
            Row(count, isUp ? "Goal" : "Start from", Box(_engine.Fmt((long)cfg.Seconds), t => ClockEngine.TryParseDuration(t, out var secs) && _engine.Set(cfg.Kind, secs)));
            Hint(count, isUp ? "Only used for the colours: they work towards this time. 0 means no goal."
                             : "5 is five minutes; 2:30 and 1:00:00 also work. Press Enter to set it. After 00:00 it runs over, like the speaker timer.");
        }

        // ---- colours
        EditPanel.Children.Add(new TextBlock { Text = "Colours", Style = (Style)FindResource("Section") });
        var col = Card();
        col.Children.Add(Check("Change colour as time runs out", cfg.ColorChange, on => { cfg.ColorChange = on; ApplyNow(); Edit(cfg); }));
        if (cfg.ColorChange)
        {
            static string Num(double d) => d.ToString(CultureInfo.InvariantCulture);
            Row(col, "Green above", Box(Num(cfg.WarnAtMin), t => Minutes(t, m => cfg.WarnAtMin = m), live: true));
            Row(col, "Red from", Box(Num(cfg.DangerAtMin), t => Minutes(t, m => cfg.DangerAtMin = m), live: true));
            Hint(col, cfg.Mode == TimerMode.Up ? "Minutes left to the goal, yellow in between. With no goal it stays one colour." : "Minutes left, yellow in between.");
        }
        if (!cfg.ColorChange || cfg.Mode == TimerMode.Up)
        {
            var pick = new ColorPicker { Hex = cfg.Color };
            pick.ColorChanged += (o, e) => { if (IsHex(pick.Hex)) { cfg.Color = pick.Hex; Any_Changed(o, e); } };
            Row(col, "One colour", pick);
        }

        var remove = new Button { Content = "Remove this timer", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        remove.Click += (_, _) =>
        {
            int rx = _out.Status().TryGetValue(cfg.Kind, out var v) ? v.connections : 0;
            if (MessageBox.Show(this, $"Remove {cfg.Name}?" + (cfg.Enabled ? $"\n\nIts NDI source {cfg.NdiName} goes away" + (rx > 0 ? $", and {rx} receiver{(rx == 1 ? " is" : "s are")} using it." : ".") : ""),
                                "Timer+", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            _s.Remove(cfg.Kind); ApplyNow(); CloseEdit();
        };
        EditPanel.Children.Add(remove);
    }

    private string UniqueNdi(string name, ClockConfig mine)
    {
        string n = name;
        for (int i = 2; _s.Clocks.Any(c => c != mine && c.NdiName.Trim().Equals(n, StringComparison.OrdinalIgnoreCase)); i++) n = $"{name} {i}";
        return n;
    }

    // ===================================================================== operate
    private void BuildPresets()
    {
        PresetPanel.Children.Clear();
        foreach (var m in _s.PresetMinutes())
        {
            var b = new Button { Content = m < 1 ? $"{m * 60:0} s" : $"{m:0.##} min", Style = (Style)FindResource("Adj"), ToolTip = "Set the timer (doesn't start it)" };
            double secs = m * 60;
            b.Click += (_, _) => _engine.TimerSet(secs);
            PresetPanel.Children.Add(b);
        }
    }

    private void BuildAdjust()
    {
        foreach (int m in new[] { -60, -30, -15, -10, -5, -1, 1, 5, 10, 15, 30, 60 })
            {
                var b = new Button { Content = (m > 0 ? "+" : "−") + Math.Abs(m), Style = (Style)FindResource("Adj"), ToolTip = $"{(m > 0 ? "Add" : "Remove")} {Math.Abs(m)} minute{(Math.Abs(m) == 1 ? "" : "s")}" };
                int s = m * 60;
                b.Click += (_, _) => _engine.TimerAdjust(s);
                AdjustGrid.Children.Add(b);
            }
    }

    private void Start_Click(object sender, RoutedEventArgs e) => _engine.TimerStart();
    private void Pause_Click(object sender, RoutedEventArgs e) => _engine.TimerPause();
    private void Stop_Click(object sender, RoutedEventArgs e) => _engine.TimerStop();
    private void Reset_Click(object sender, RoutedEventArgs e) => _engine.TimerReset();

    private bool ReadCustom(out double secs)
    {
        if (ClockEngine.TryParseDuration(CustomTime.Text, out secs)) { CustomTime.ClearValue(BorderBrushProperty); return true; }
        CustomTime.BorderBrush = (Brush)FindResource("Bad");
        return false;
    }
    private void Set_Click(object sender, RoutedEventArgs e) { if (ReadCustom(out var s)) _engine.TimerSet(s); }
    private void SetStart_Click(object sender, RoutedEventArgs e) { if (ReadCustom(out var s)) { _engine.TimerSet(s); _engine.TimerStart(); } }
    private void CustomTime_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { Set_Click(sender, e); e.Handled = true; } }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.FocusedElement is not (TextBox or ComboBox or ComboBoxItem or MenuItem)) { _engine.TimerToggle(); e.Handled = true; }
    }

    private string _mainRx = "";

    private void UpdateReadout()
    {
        var t = _engine.Timer(ClockEngine.Now);
        BigTime.Text = t.Text;
        BigTime.Foreground = new SolidColorBrush(t.Color);
        string state = t.Over ? (t.Running ? "Over time" : "Over time, paused") : t.Running ? "Running" : t.Seconds == (int)Math.Round(t.Duration) ? "Ready" : "Paused";
        BigState.Text = $"{state}, set to {_engine.Fmt((long)t.Duration)}, {_mainRx}";
        Line.Update(t.Duration, t.Left, _s.WarnAtMin * 60, _s.DangerAtMin * 60,
            ClockEngine.Parse(_s.ColorGreen, Colors.LimeGreen), ClockEngine.Parse(_s.ColorYellow, Colors.Gold), ClockEngine.Parse(_s.ColorRed, Colors.Red));
        if (TilesView.Visibility != Visibility.Visible) return;
        foreach (var tile in _tiles)
        {
            var face = _engine.Face(tile.Cfg.Kind, ClockEngine.Now);
            if (face.Key != tile.Shown)
            {
                tile.Shown = face.Key;
                tile.Time.Inlines.Clear();
                foreach (var l in face.Lines)
                {
                    if (tile.Time.Inlines.Count > 0) tile.Time.Inlines.Add(new System.Windows.Documents.LineBreak());
                    if (l.Label.Length > 0) tile.Time.Inlines.Add(new System.Windows.Documents.Run(l.Label[0] + l.Label[1..].ToLowerInvariant() + "   ") { FontSize = 28, Foreground = TileDim });
                    tile.Time.Inlines.Add(new System.Windows.Documents.Run(l.Value + (l.Suffix.Length > 0 ? " " + l.Suffix : "")) { Foreground = new SolidColorBrush(l.Color) });
                }
            }
            if (tile.Run != null) tile.Run.Content = _engine.Running(tile.Cfg.Kind) ? "Pause" : "Start";
        }
    }

    // ===================================================================== settings
    private void LoadUi()
    {
        Select(FontBox, _s.Font); SizeSlider.Value = _s.SizePct; Select(PosBox, _s.Position); Select(FormatBox, _s.Format);
        Select(ShadowBox, _s.Shadow); ShadowColor.Hex = _s.ShadowColor; ShadowSlider.Value = _s.ShadowSize;
        ColorChangeOn.IsChecked = _s.ColorChange; FlashOn.IsChecked = _s.FlashOver;
        WarnBox.Text = _s.WarnAtMin.ToString(CultureInfo.InvariantCulture); DangerBox.Text = _s.DangerAtMin.ToString(CultureInfo.InvariantCulture);
        GreenBox.Hex = _s.ColorGreen; YellowBox.Hex = _s.ColorYellow; RedBox.Hex = _s.ColorRed; NormalBox.Hex = _s.ColorNormal;
        Select(ResBox, $"{_s.Width}x{_s.Height}"); Select(FpsBox, $"{_s.FrameRateN}/{_s.FrameRateD}");
        PortBox.Text = _s.RemotePort.ToString();
        UpdateLabels();
    }

    private static void Select(ComboBox box, string tag)
    {
        foreach (ComboBoxItem it in box.Items) if ((string)it.Tag == tag) { box.SelectedItem = it; return; }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }
    private static string TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    private void Any_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        UpdateLabels();
        _apply.Stop(); _apply.Start();
    }

    private void UpdateLabels()
    {
        SizeVal.Text = $"{SizeSlider.Value:0}%";
        ShadowVal.Text = $"{ShadowSlider.Value:0}";
    }

    private static bool IsHex(string s) { try { ColorConverter.ConvertFromString(s); return true; } catch { return false; } }

    private void ApplyNow()
    {
        _s.Font = TagOf(FontBox); _s.SizePct = SizeSlider.Value; _s.Position = TagOf(PosBox); _s.Format = TagOf(FormatBox);
        _s.Shadow = TagOf(ShadowBox); if (IsHex(ShadowColor.Hex)) _s.ShadowColor = ShadowColor.Hex; _s.ShadowSize = ShadowSlider.Value;
        _s.ColorChange = ColorChangeOn.IsChecked == true; _s.FlashOver = FlashOn.IsChecked == true;
        var inv = CultureInfo.InvariantCulture;
        if (double.TryParse(WarnBox.Text, NumberStyles.Float, inv, out var w) && w >= 0) _s.WarnAtMin = w;
        if (double.TryParse(DangerBox.Text, NumberStyles.Float, inv, out var d) && d >= 0) _s.DangerAtMin = d;
        if (IsHex(GreenBox.Hex)) _s.ColorGreen = GreenBox.Hex;
        if (IsHex(YellowBox.Hex)) _s.ColorYellow = YellowBox.Hex;
        if (IsHex(RedBox.Hex)) _s.ColorRed = RedBox.Hex;
        if (IsHex(NormalBox.Hex)) _s.ColorNormal = NormalBox.Hex;
        var res = TagOf(ResBox).Split('x'); _s.Width = int.Parse(res[0]); _s.Height = int.Parse(res[1]);
        var fr = TagOf(FpsBox).Split('/'); _s.FrameRateN = int.Parse(fr[0]); _s.FrameRateD = int.Parse(fr[1]);
        if (int.TryParse(PortBox.Text, out var port) && port is > 1024 and < 65535) _s.RemotePort = port;

        bool mainOn = _s.Find(ClockKind.Timer)!.Enabled;
        if (!mainOn) MainPreview.Source = null;
        MainPreviewOff.Visibility = mainOn ? Visibility.Collapsed : Visibility.Visible;

        _engine.ApplySettings(_s);
        _out.Apply(_s);
        _s.Save();
        if (_s.RemotePort != _remotePort) StartRemote();
        UpdateStatus();
    }

    /// <summary>From Companion / the web remote: switch a clock on or off (null = toggle).</summary>
    private bool SetClockEnabled(string kind, bool? on)
    {
        if (_s.Find(kind) is not { } cfg) return false;
        Dispatcher.BeginInvoke(() => { cfg.Enabled = on ?? !cfg.Enabled; ApplyNow(); });
        return true;
    }

    private IReadOnlyDictionary<string, bool> EnabledMap()
    {
        return _s.Clocks.ToDictionary(c => c.Kind, c => c.Enabled);
    }

    // ===================================================================== remote / status
    private async void StartRemote()
    {
        var old = _remote; _remote = null;
        if (old != null) await old.DisposeAsync();
        _remotePort = _s.RemotePort;
        var r = new RemoteServer(_engine, _remotePort, SetClockEnabled, EnabledMap) { Feeds = () => _out.Status().Values.Select(v => (v.name, v.connections)) };
        try { await r.StartAsync(); _remote = r; }
        catch (Exception ex) { ErrorText.Text = $"Remote/Companion port {_remotePort} is busy ({ex.GetBaseException().Message}). Pick another port."; }
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var st = _out.Status();
        int on = st.Count, viewers = st.Values.Sum(v => v.connections);
        if (!_out.NdiReady && _out.Error.Length > 0) { NdiDot.Fill = (Brush)FindResource("Bad"); NdiStatus.Text = "NDI unavailable"; }
        else if (on == 0) { NdiDot.Fill = (Brush)FindResource("Idle"); NdiStatus.Text = "No clocks switched on"; }
        else { NdiDot.Fill = (Brush)FindResource(viewers > 0 ? "Live" : "Idle"); NdiStatus.Text = $"{on} NDI source{(on == 1 ? "" : "s")}, {viewers} receiver{(viewers == 1 ? "" : "s")}"; }
        string Rx(string id) => st.TryGetValue(id, out var v) ? v.connections == 0 ? "no receivers" : v.connections == 1 ? "1 receiver" : $"{v.connections} receivers" : "NDI off";
        _mainRx = Rx(ClockKind.Timer);
        bool main = _s.Find(ClockKind.Timer)!.Enabled;
        ShowNdi(MainNdi, main);
        MainFrame.BorderBrush = main ? (Brush)FindResource("Accent") : TileOff;
        foreach (var t in _tiles)
        {
            t.Name.Text = t.Cfg.Display;
            t.Status.Text = t.Cfg.Mode == TimerMode.ToTime ? $"to {ClockEngine.ShortTime(t.Cfg.Target)}, {Rx(t.Cfg.Kind)}" : Rx(t.Cfg.Kind);
            t.Frame.BorderBrush = t.Cfg.Enabled ? (Brush)FindResource("Accent") : TileOff;
            ShowNdi(t.Ndi, t.Cfg.Enabled);
        }
        var err = _out.Error;
        if (err.Length > 0) ErrorText.Text = err;
        else if (_remote != null && ErrorText.Text.StartsWith("Remote/")) ErrorText.Text = "";
        int clients = _remote?.ClientCount ?? 0;
        RemoteClients.Text = _remote == null ? "not running" : $"{clients} connected";
        RemoteUrls.Text = string.Join("\n", LocalIps().Select(ip => $"http://{ip}:{_remotePort}"));
    }

    private static List<string> LocalIps()
    {
        var list = new List<(string ip, int rank)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = ni.GetIPProperties();
            int rank = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) ? 0 : 1;
            foreach (var a in props.UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address) && !a.Address.ToString().StartsWith("169.254."))
                    list.Add((a.Address.ToString(), rank));
        }
        var ips = list.OrderBy(x => x.rank).Select(x => x.ip).Distinct().Take(2).ToList();
        ips.Add("localhost");
        return ips;
    }

    private void CompanionFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Companion");
        if (!Directory.Exists(dir)) dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Companion"));
        if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        else MessageBox.Show(this, "The Companion module and page come with the Production+ installer (in the install folder under Companion).", "Timer+");
    }

    // ===================================================================== Companion on this PC
    /// <summary>The Companion folder that ships with the suite (module package + Timer+ page).</summary>
    private static string? CompanionDir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Companion");
        if (Directory.Exists(dir)) return dir;
        // development build: walk up to the source tree
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var src = Path.Combine(d.FullName, "ProdPlusCompanion");
            if (Directory.Exists(src) && Directory.GetFiles(src, "*.tgz").Length > 0) return src;
        }
        return null;
    }

    private static (string? tgz, string? page) CompanionFiles()
    {
        var dir = CompanionDir();
        if (dir == null) return (null, null);
        var tgz = Directory.GetFiles(dir, CompanionLink.ModuleId + "-*.tgz").OrderBy(f => f).LastOrDefault();
        var page = Path.Combine(dir, "Timer+ page.companionconfig");
        return (tgz, File.Exists(page) ? page : null);
    }

    private static string PackageVersion(string tgz) => Path.GetFileNameWithoutExtension(tgz)[(CompanionLink.ModuleId.Length + 1)..];

    private bool _compBusy;

    private async Task CompRefresh()
    {
        int port = CompanionLink.FindPort();
        var (tgz, _) = CompanionFiles();
        var installed = CompanionLink.InstalledModuleVersions();
        bool running;
        List<int> empty = new();
        try { await using var link = await CompanionLink.ConnectAsync(port); running = true; empty = await CompanionLink.EmptyPages(port); }
        catch { running = false; }

        string mod = installed.Count == 0 ? "Production+ module not installed"
                   : tgz != null && installed.Contains(PackageVersion(tgz)) ? $"Production+ module {installed.Last()} installed"
                   : $"Production+ module {installed.Last()} installed (an update is available)";
        CompDot.Fill = (Brush)FindResource(!running ? "Idle" : installed.Count > 0 ? "Live" : "Warn");
        CompStatus.Text = running ? $"Companion is running (port {port}). {mod}" : $"Companion isn't running on this PC. {mod}";
        CompInstallBtn.Content = installed.Count > 0 && tgz != null && installed.Contains(PackageVersion(tgz)) ? "Reinstall the Production+ module" : "Install the Production+ module";
        CompInstallBtn.IsEnabled = CompPageBtn.IsEnabled = running && tgz != null && !_compBusy;
        if (tgz == null) CompStatus.Text += ". The module files are missing from this install";
        if (running && string.IsNullOrWhiteSpace(CompPage.Text) && empty.Count > 0) CompPage.Text = empty[0].ToString();
        if (running) CompPageHint.Text = (empty.Count > 0 ? $"Empty pages: {string.Join(", ", empty.Take(8))}{(empty.Count > 8 ? " …" : "")}. " : "There are no empty pages. ")
                                         + "The Timer+ page replaces whatever is on the page you pick.";
    }

    private async void CompRefresh_Click(object sender, RoutedEventArgs e) => await CompRefresh();

    private async void CompInstall_Click(object sender, RoutedEventArgs e)
    {
        var (tgz, _) = CompanionFiles();
        if (tgz == null) return;
        _compBusy = true; CompInstallBtn.IsEnabled = CompPageBtn.IsEnabled = false;
        try
        {
            await using var link = await CompanionLink.ConnectAsync(CompanionLink.FindPort());
            bool live = await link.InstallModule(await File.ReadAllBytesAsync(tgz));
            int moved = live ? await link.UseNewestModule() : 0;
            if (live) CompStatus.Text = "Module installed. In Companion it's listed under Connections as Showstream: Production+."
                                        + (moved > 0 ? $" {moved} connection(s) moved to the newest version; older versions removed." : "");
            else MessageBox.Show(this, "The module is installed in Companion's modules folder.\n\nRestart Companion (quit it from the tray icon and open it again) so it loads Showstream: Production+.", "Timer+", MessageBoxButton.OK, MessageBoxImage.Information);
            await Task.Delay(1200);
        }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't install the module:\n\n" + ex.Message, "Timer+", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { _compBusy = false; await CompRefresh(); }
    }

    private async void CompPage_Click(object sender, RoutedEventArgs e)
    {
        var (tgz, page) = CompanionFiles();
        if (page == null || tgz == null) return;
        if (!int.TryParse(CompPage.Text.Trim(), out int target) || target < 1 || target > 999)
        {
            CompPage.BorderBrush = (Brush)FindResource("Bad"); return;
        }
        CompPage.ClearValue(BorderBrushProperty);
        int port = CompanionLink.FindPort();
        var empty = await CompanionLink.EmptyPages(port);
        if (!empty.Contains(target) &&
            MessageBox.Show(this, $"Page {target} already has buttons on it. Replace them with the Timer+ page?", "Timer+",
                            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _compBusy = true; CompInstallBtn.IsEnabled = CompPageBtn.IsEnabled = false;
        try
        {
            await using var link = await CompanionLink.ConnectAsync(port);
            // the page needs the module's actions: install it first if it isn't there yet
            if (!CompanionLink.InstalledModuleVersions().Contains(PackageVersion(tgz)) && !await link.InstallModule(await File.ReadAllBytesAsync(tgz)))
            {
                MessageBox.Show(this, "The module was copied into Companion's modules folder. Restart Companion, then press this button again to add the page.", "Timer+", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await link.UseNewestModule();   // the page's actions come from the newest module, so the connection must use it
            string label = await link.ImportPage(await File.ReadAllBytesAsync(page), target);
            CompStatus.Text = $"The Timer+ page is on page {target}, using the '{label}' connection.";
            CompPage.Text = "";
            await Task.Delay(1500);
        }
        catch (NotSupportedException ex) { MessageBox.Show(this, ex.Message, "Timer+", MessageBoxButton.OK, MessageBoxImage.Information); CompanionFolder_Click(this, new RoutedEventArgs()); }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't add the page:\n\n" + ex.Message, "Timer+", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { _compBusy = false; await CompRefresh(); }
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    private void DarkTitleBar()
    {
        try { int on = 1; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4); } catch { }
    }
}
