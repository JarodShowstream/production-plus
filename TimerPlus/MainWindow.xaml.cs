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

    private sealed class ClockCard
    {
        public required string Kind;
        public required CheckBox On;
        public required TextBox Name;
        public required TextBox Title;
        public required TextBlock Status;
        public required Image Preview;
        public TextBox? Extra;               // target time / presets
        public CheckBox? Opt1, Opt2;          // 24 h / seconds
    }
    private readonly Dictionary<string, ClockCard> _cards = new();

    private static readonly string[] Fonts = { "Bahnschrift SemiBold", "Bahnschrift", "Segoe UI Semibold", "Segoe UI Bold", "Arial Bold", "Consolas Bold", "Cascadia Mono SemiBold" };

    public MainWindow()
    {
        InitializeComponent();
        _engine = new ClockEngine(_s);
        _out = new OutputManager(_engine, _s);
        _out.FrameRendered += (kind, bmp) => Dispatcher.BeginInvoke(() => ShowPreview(kind, bmp));
        _out.Ticked += () => _remote?.Refresh();

        foreach (var f in Fonts) FontBox.Items.Add(new ComboBoxItem { Content = f, Tag = f, FontFamily = new FontFamily(f.Replace(" SemiBold", "").Replace(" Semibold", "").Replace(" Bold", "")) });
        foreach (var k in ClockKind.All) BuildClockCard(k);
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
        Closing += (_, _) => { _s.Save(); _out.Dispose(); _ = _remote?.DisposeAsync(); };
    }

    // ===================================================================== clock cards
    private void BuildClockCard(string kind)
    {
        var cfg = _s.Clock(kind);
        var card = new Border { Style = (Style)FindResource("CardStyle"), Padding = new Thickness(14) };
        var stack = new StackPanel();
        card.Child = stack;

        var head = new DockPanel();
        var badge = new Border { Style = (Style)FindResource("Badge"), VerticalAlignment = VerticalAlignment.Center };
        var status = new TextBlock { FontSize = 11.5, Text = "off" };
        badge.Child = status;
        DockPanel.SetDock(badge, Dock.Right);
        head.Children.Add(badge);
        var on = new CheckBox { Content = ClockKind.Title(kind), FontWeight = FontWeights.SemiBold, FontSize = 14, IsChecked = cfg.Enabled };
        on.Checked += Any_Changed; on.Unchecked += Any_Changed;
        head.Children.Add(on);
        stack.Children.Add(head);

        string blurb = kind switch
        {
            ClockKind.Timer => "The main countdown. At zero a + appears and it counts up.",
            ClockKind.ToTime => "Counts down to a time of day (a show start, a break end), then counts up past it.",
            ClockKind.TimeOfDay => "The current time from this PC's clock.",
            ClockKind.CountUp => "A stopwatch: start, pause and reset it here or from Companion.",
            _ => "Time of day, the timer and the count up stacked on one board, for a confidence or green-room screen.",
        };
        stack.Children.Add(new TextBlock { Text = blurb, Style = (Style)FindResource("Hint"), Margin = new Thickness(26, 2, 0, 10) });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        int row = 0;
        TextBox AddRow(string label, string value, string tip = "")
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
            var l = new TextBlock { Text = label, Style = (Style)FindResource("Label") };
            Grid.SetRow(l, row); grid.Children.Add(l);
            var tb = new TextBox { Text = value, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip.Length > 0 ? tip : null };
            tb.TextChanged += Any_Changed;
            Grid.SetRow(tb, row); Grid.SetColumn(tb, 1); grid.Children.Add(tb);
            row++;
            return tb;
        }
        var name = AddRow("NDI name", cfg.NdiName);
        var title = AddRow("Caption", cfg.Title, "Optional text above the time, e.g. TIME REMAINING");
        var c = new ClockCard { Kind = kind, On = on, Name = name, Title = title, Status = status, Preview = new Image() };
        if (kind == ClockKind.Timer) c.Extra = AddRow("Presets", _s.Presets, "Preset buttons, in minutes, e.g. 1, 3, 5, 10, 15, 30, 60");
        if (kind == ClockKind.ToTime) c.Extra = AddRow("Count to", ToDisplayTime(_s.TargetTime), "A time of day: 19:30 or 7:30 PM");
        stack.Children.Add(grid);

        if (kind == ClockKind.TimeOfDay)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            c.Opt1 = new CheckBox { Content = "24-hour", IsChecked = _s.Use24h, Margin = new Thickness(0, 0, 20, 0) };
            c.Opt2 = new CheckBox { Content = "Seconds", IsChecked = _s.TodSeconds };
            foreach (var cb in new[] { c.Opt1, c.Opt2 }) { cb.Checked += Any_Changed; cb.Unchecked += Any_Changed; p.Children.Add(cb); }
            stack.Children.Add(p);
        }
        if (kind is ClockKind.CountUp or ClockKind.Production)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            p.Children.Add(new TextBlock { Text = kind == ClockKind.Production ? "Elapsed" : "Count up", Foreground = (Brush)FindResource("Dim"), Width = 100 });
            foreach (var (label, act) in new (string, Action)[] { ("Start", _engine.CountStart), ("Pause", _engine.CountPause), ("Reset", _engine.CountReset) })
            {
                var b = new Button { Content = label, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
                b.Click += (_, _) => act();
                p.Children.Add(b);
            }
            stack.Children.Add(p);
        }

        // small preview of this clock's NDI picture
        var pv = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Margin = new Thickness(0, 12, 0, 0), Height = 120,
            Background = (Brush)FindResource("Checker"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1) };
        c.Preview.Stretch = Stretch.Uniform;
        RenderOptions.SetBitmapScalingMode(c.Preview, BitmapScalingMode.HighQuality);
        pv.Child = c.Preview;
        stack.Children.Add(pv);

        _cards[kind] = c;
        ClockPanel.Children.Add(card);
    }

    private static string ToDisplayTime(string t) => ClockEngine.TryParseTimeOfDay(t, out var ts) ? ts.ToString(@"hh\:mm") : t;

    private void ShowPreview(string kind, BitmapSource bmp)
    {
        if (_cards.TryGetValue(kind, out var c)) c.Preview.Source = bmp;
        if (kind == ClockKind.Timer) MainPreview.Source = bmp;
    }

    // ===================================================================== operate
    private void BuildPresets()
    {
        PresetPanel.Children.Clear();
        foreach (var m in _s.PresetMinutes())
        {
            var b = new Button { Content = m < 1 ? $"{m * 60:0} s" : $"{m:0.##} min", MinWidth = 78, Padding = new Thickness(10, 9, 10, 9), Margin = new Thickness(0, 0, 6, 8),
                FontWeight = FontWeights.SemiBold, ToolTip = "Set the timer (doesn't start it)" };
            double secs = m * 60;
            b.Click += (_, _) => _engine.TimerSet(secs);
            PresetPanel.Children.Add(b);
        }
    }

    private void BuildAdjust()
    {
        foreach (int sign in new[] { 1, -1 })
            foreach (int m in new[] { 1, 5, 10, 15, 30, 60 })
            {
                var b = new Button { Content = (sign > 0 ? "+" : "−") + m, Style = (Style)FindResource("Adj"), ToolTip = $"{(sign > 0 ? "Add" : "Remove")} {m} minute{(m == 1 ? "" : "s")}" };
                int s = sign * m * 60;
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
        if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox) { _engine.TimerToggle(); e.Handled = true; }
    }

    private void UpdateReadout()
    {
        var t = _engine.Timer(ClockEngine.Now);
        BigTime.Text = t.Text;
        BigTime.Foreground = new SolidColorBrush(t.Color);
        string state = t.Over ? (t.Running ? "Over time" : "Over time · paused") : t.Running ? "Running" : t.Seconds == (int)Math.Round(t.Duration) ? "Ready" : "Paused";
        BigState.Text = $"{state}  ·  set to {_engine.Fmt((long)t.Duration)}";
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

        foreach (var c in _cards.Values)
        {
            var cfg = _s.Clock(c.Kind);
            cfg.Enabled = c.On.IsChecked == true;
            if (c.Name.Text.Trim().Length > 0) cfg.NdiName = c.Name.Text.Trim();
            cfg.Title = c.Title.Text;
            if (c.Kind == ClockKind.Timer && c.Extra != null && _s.Presets != c.Extra.Text) { _s.Presets = c.Extra.Text; BuildPresets(); }
            if (c.Kind == ClockKind.ToTime && c.Extra != null)
            {
                bool ok = ClockEngine.TryParseTimeOfDay(c.Extra.Text, out var ts);
                if (ok) _s.TargetTime = ts.ToString(@"hh\:mm\:ss");
                if (ok) c.Extra.ClearValue(BorderBrushProperty); else c.Extra.BorderBrush = (Brush)FindResource("Bad");
            }
            if (c.Kind == ClockKind.TimeOfDay) { _s.Use24h = c.Opt1!.IsChecked == true; _s.TodSeconds = c.Opt2!.IsChecked == true; }
            if (!cfg.Enabled) { c.Preview.Source = null; if (c.Kind == ClockKind.Timer) MainPreview.Source = null; }
        }
        MainPreviewOff.Visibility = _s.Clock(ClockKind.Timer).Enabled ? Visibility.Collapsed : Visibility.Visible;

        _engine.ApplySettings(_s);
        _out.Apply(_s);
        _s.Save();
        if (_s.RemotePort != _remotePort) StartRemote();
        UpdateStatus();
    }

    /// <summary>From Companion / the web remote: switch a clock on or off (null = toggle).</summary>
    private bool SetClockEnabled(string kind, bool? on)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var cb = _cards[kind].On;
            cb.IsChecked = on ?? cb.IsChecked != true;   // fires Any_Changed → applies
        });
        return true;
    }

    private IReadOnlyDictionary<string, bool> EnabledMap()
    {
        lock (_s) return _s.Clocks.ToDictionary(c => c.Kind, c => c.Enabled);
    }

    // ===================================================================== remote / status
    private async void StartRemote()
    {
        var old = _remote; _remote = null;
        if (old != null) await old.DisposeAsync();
        _remotePort = _s.RemotePort;
        var r = new RemoteServer(_engine, _remotePort, SetClockEnabled, EnabledMap);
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
        else { NdiDot.Fill = (Brush)FindResource(viewers > 0 ? "Live" : "Idle"); NdiStatus.Text = $"{on} NDI source{(on == 1 ? "" : "s")} · {viewers} receiver{(viewers == 1 ? "" : "s")}"; }
        foreach (var c in _cards.Values)
        {
            if (st.TryGetValue(c.Kind, out var v)) c.Status.Text = v.connections > 0 ? $"live · {v.connections} rx" : "on · no receivers";
            else c.Status.Text = "off";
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
        CompStatus.Text = running ? $"Companion is running (port {port}) · {mod}" : $"Companion isn't running on this PC · {mod}";
        CompInstallBtn.Content = installed.Count > 0 && tgz != null && installed.Contains(PackageVersion(tgz)) ? "Reinstall the Production+ module" : "Install the Production+ module";
        CompInstallBtn.IsEnabled = CompPageBtn.IsEnabled = running && tgz != null && !_compBusy;
        if (tgz == null) CompStatus.Text += " · module files missing from this install";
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
            if (live) CompStatus.Text = "Module installed. In Companion it's listed under Connections as Showstream: Production+.";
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
