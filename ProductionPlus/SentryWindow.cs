using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ProductionPlus;

/// <summary>A PC Sentry+ knows about. Remembered between runs, so a PC that is off still shows (and can be woken).</summary>
public sealed class KnownPc
{
    public string Machine { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Mac { get; set; } = "";
}

/// <summary>sentry.json: the known PCs and the warning limits (edit the file to change the limits).</summary>
public sealed class SentryConfig
{
    public List<KnownPc> Pcs { get; set; } = new();
    public double BusyPercent { get; set; } = 90;
    public double BusySeconds { get; set; } = 10;
    public double DiskFreeGb { get; set; } = 5;
    public double LowFpsPercent { get; set; } = 80;      // of the feed's own frame rate
}

/// <summary>Sentry+: every PC running the Production+ agent, its apps, link, load and alerts.</summary>
public sealed class SentryWindow : Window
{
    private sealed class Pc
    {
        public required KnownPc Known;
        public AgentState? State;
        public DateTime LastOk;
        public bool Online, Polling, WasOnline;
        public string Boot = ""; public long Seq;
        public readonly Dictionary<string, int> Feeds = new();        // receivers at the last poll
        public DateTime? HotSince, WakeAt;
        public bool HotWarned, DiskWarned;
        public string Message = "", Drawn = "";
        public readonly HashSet<string> Slow = new();                 // feeds already reported as slow
        public readonly Dictionary<string, int> SlowPolls = new();
        public readonly Dictionary<string, List<double>> History = new();   // last 2 minutes, for the Health graphs
        public event Action? Polled;
        public void RaisePolled() => Polled?.Invoke();
        public void Keep(string key, double v) { if (!History.TryGetValue(key, out var l)) History[key] = l = new(); l.Add(v); if (l.Count > 60) l.RemoveAt(0); }
        public required Border Card;
    }

    private static string ConfigPath => System.IO.Path.Combine(Suite.DataDir, "sentry.json");
    private static string LogPath => System.IO.Path.Combine(Suite.DataDir, "sentry-alerts.log");

    private readonly SentryConfig _cfg = new();
    private readonly bool _local;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly HttpClient _act = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly List<Pc> _pcs = new();
    private readonly WrapPanel _panel = new() { Margin = new Thickness(16, 14, 16, 6) };
    private readonly TextBlock _empty, _bannerText, _summary;
    private readonly Border _banner;
    private readonly ListBox _log = new() { Height = 120, BorderThickness = new Thickness(0) };
    private readonly List<string> _unack = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource _cts = new();
    private readonly string _version = Updater.Current.ToString(3);
    private readonly Button _rec;
    private RecorderWindow? _recWin;

    private Brush Res(string key) => (Brush)FindResource(key);
    private static Brush Hex(string h) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(h));

    public SentryWindow(bool local)
    {
        _local = local;
        Title = "Sentry+"; Width = 1360; Height = 880; MinWidth = 760; MinHeight = 520;
        Style = (Style)FindResource("DarkWindow"); WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/sentryplus.ico"));
        Showstream.Theming.ThemeManager.TitleBar(this);

        var root = new DockPanel();
        // header
        var head = new DockPanel { LastChildFill = true };
        var logo = new Image { Source = new BitmapImage(new Uri("pack://application:,,,/Assets/sentryplus_256.png")), Width = 60, Height = 60, Margin = new Thickness(0, 0, 16, 0) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        head.Children.Add(logo);
        var toggle = new Showstream.Theming.ThemeToggle { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(toggle, Dock.Right); head.Children.Add(toggle);
        var add = Btn("Add", "Add a PC that isn't found by itself", async () => { }); add.Margin = new Thickness(8, 0, 0, 0);
        var ip = new TextBox { Width = 150, VerticalAlignment = VerticalAlignment.Center, ToolTip = "IP address of a PC running the agent" };
        add.Click += (_, _) => { if (IPAddress.TryParse(ip.Text.Trim(), out var a)) { Found(a.ToString(), a.ToString(), null); ip.Clear(); } else ip.BorderBrush = Res("Bad"); };
        ip.TextChanged += (_, _) => ip.ClearValue(BorderBrushProperty);
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        addRow.Children.Add(new TextBlock { Text = "Add PC by IP", Foreground = Res("Dim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        addRow.Children.Add(ip); addRow.Children.Add(add);
        DockPanel.SetDock(addRow, Dock.Right); head.Children.Add(addRow);
        _rec = new Button { Content = "Recorder", ToolTip = "Make sure vMix is recording at the show's start times", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        _rec.Click += (_, _) => { if (_recWin is { IsLoaded: true }) _recWin.Activate(); else { _recWin = new RecorderWindow(this); _recWin.Show(); } };
        DockPanel.SetDock(_rec, Dock.Right); head.Children.Add(_rec);
        var ready = new Button { Content = "Show ready", ToolTip = "Make this PC show ready: power, notifications, updates, background apps", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        ready.Click += (_, _) => new ShowReadyWindow(this).Show();
        DockPanel.SetDock(ready, Dock.Right); head.Children.Add(ready);
        var mode = new Showstream.Theming.ModeToggle { Folder = "ProductionPlus", Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(mode, Dock.Right); head.Children.Add(mode);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Sentry+", FontSize = 26, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Bahnschrift") });
        _summary = new TextBlock { Foreground = Res("Dim") }; titles.Children.Add(_summary);
        head.Children.Add(titles);
        Dock_(root, new Border { Padding = new Thickness(24, 16, 24, 16), BorderBrush = Hex("#FFC400"), BorderThickness = new Thickness(0, 0, 0, 3), Child = head }, Dock.Top);

        // alert banner
        var ack = new Button { Content = "Acknowledge", Padding = new Thickness(14, 6, 14, 6), VerticalAlignment = VerticalAlignment.Center };
        ack.Click += (_, _) => { _unack.Clear(); ShowBanner(); };
        DockPanel.SetDock(ack, Dock.Right);
        _bannerText = new TextBlock { Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var bp = new DockPanel(); bp.Children.Add(ack); bp.Children.Add(_bannerText);
        _banner = new Border { Background = Hex("#C62828"), Padding = new Thickness(24, 10, 24, 10), Child = bp, Visibility = Visibility.Collapsed };
        Dock_(root, _banner, Dock.Top);

        // alert log
        _log.Background = Brushes.Transparent; _log.Foreground = Res("Dim");
        var logBox = new StackPanel { Margin = new Thickness(24, 4, 24, 14) };
        logBox.Children.Add(new TextBlock { Text = "Alert log", Style = (Style)FindResource("Section") });
        logBox.Children.Add(_log);
        Dock_(root, logBox, Dock.Bottom);

        _empty = new TextBlock { Text = "No PCs found yet. Each PC needs the Production+ agent running (tray icon), on this network.", Style = (Style)FindResource("Hint"), Margin = new Thickness(28, 24, 28, 0) };
        var body = new StackPanel(); body.Children.Add(_empty); body.Children.Add(_panel);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        // a faint watchtower behind everything: Sentry+'s mark, drawn in the theme's text colour so it follows light and dark
        Content = new Grid { Children = { Watchtower(), root } };

        try { if (!local && File.Exists(ConfigPath)) { _cfg = JsonSerializer.Deserialize<SentryConfig>(File.ReadAllText(ConfigPath)) ?? new(); foreach (var k in _cfg.Pcs) AddPc(k); } } catch { }
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        _ = Listen();
        Tick();
        Closed += (_, _) => { _timer.Stop(); _cts.Cancel(); };
    }

    private static void Dock_(DockPanel p, UIElement e, Dock d) { DockPanel.SetDock(e, d); p.Children.Add(e); }

    private UIElement Watchtower() => Watchtower(Res("Text"), Res("Bg"));

    /// <summary>
    /// Sentry+'s mark: an octagonal concrete lookout tower (column, platform with railing and floodlights, glazed cabin, cap),
    /// drawn as flat-shaded facets so it reads as 3D. Each facet is backed with the window colour so nearer parts hide farther ones;
    /// the whole thing is then drawn at a few percent, in the theme's text colour, so it follows light and dark.
    /// </summary>
    internal static FrameworkElement Watchtower(Brush ink, Brush bg)
    {
        const double Cx = 170, Cy = 500, Tilt = 0.32, Turn = 8 * Math.PI / 180;     // a slight look from above, turned a little
        var c = new Canvas { Width = 340, Height = 540 };
        Point P(double r, double ang, double y) => new(Cx + r * Math.Cos(ang + Turn), Cy - y + r * Math.Sin(ang + Turn) * Tilt);
        double V(int i) => (22.5 + 45 * i) * Math.PI / 180;                          // octagon corners
        double Facing(int i) => Math.Sin((45 + 45 * i) * Math.PI / 180 + Turn);       // > 0: the face looks towards us
        double Shade(int i) => 0.75 - 0.5 * (Math.Cos((45 + 45 * i) * Math.PI / 180 + Turn - 2.4) + 1) / 2;   // light from the front left
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string Poly(params Point[] p) => "M" + string.Join(" L", p.Select(q => q.X.ToString("0.#", inv) + "," + q.Y.ToString("0.#", inv))) + " Z";
        void Add(string data, double fill, bool back = true, double edge = 0.55, double width = 0.9)
        {
            var g = Geometry.Parse(data);
            if (back) c.Children.Add(new System.Windows.Shapes.Path { Data = g, Fill = bg });
            if (fill > 0) c.Children.Add(new System.Windows.Shapes.Path { Data = g, Fill = ink, Opacity = fill });
            if (edge > 0) c.Children.Add(new System.Windows.Shapes.Path { Data = g, Stroke = ink, StrokeThickness = width, Opacity = edge, StrokeLineJoin = PenLineJoin.Round });
        }
        void Prism(double r, double y0, double y1, double top = 0.12, bool seams = false)
        {
            foreach (int i in Enumerable.Range(0, 8).Where(i => Facing(i) > 0).OrderBy(Facing))
                Add(Poly(P(r, V(i), y0), P(r, V(i + 1), y0), P(r, V(i + 1), y1), P(r, V(i), y1)), Shade(i));
            if (top >= 0) Add(Poly(Enumerable.Range(0, 8).Select(i => P(r, V(i), y1)).ToArray()), top);
            if (seams) foreach (int i in Enumerable.Range(0, 8).Where(i => Facing(i) > 0)) Add($"M{F(P(r, V(i), (y0 + y1) / 2))} L{F(P(r, V(i + 1), (y0 + y1) / 2))}", 0, false, 0.5);
        }
        string F(Point q) => q.X.ToString("0.#", inv) + "," + q.Y.ToString("0.#", inv);
        void Rail(bool front)
        {
            const double R = 146, Y = 346, H = 32;
            foreach (int i in Enumerable.Range(0, 8).Where(i => Facing(i) > 0 == front))
                Add($"M{F(P(R, V(i), Y + H))} L{F(P(R, V(i + 1), Y + H))} M{F(P(R, V(i), Y + H / 2))} L{F(P(R, V(i + 1), Y + H / 2))} M{F(P(R, V(i), Y))} L{F(P(R, V(i), Y + H))} M{F(P(R, V(i + 1), Y))} L{F(P(R, V(i + 1), Y + H))}", 0, false, front ? 0.8 : 0.4, 1.4);
        }

        // ground shadow, falling to the back left
        Add(Poly(Enumerable.Range(0, 8).Select(i => { var q = P(78, V(i), 0); return new Point(q.X - 70, q.Y - 6); }).Concat(Enumerable.Range(0, 8).Select(i => P(78, V(7 - i), 0))).ToArray()), 0.18, false, 0);
        Prism(70, 0, 330, -1, seams: true);         // column, with its pour line half way up
        Rail(front: false);
        Prism(150, 330, 346, 0.1);                  // platform slab
        Prism(90, 346, 384, -1);                    // cabin wall
        // glazed band: corner posts and dark glass on each face we can see
        foreach (int i in Enumerable.Range(0, 8).Where(i => Facing(i) > 0).OrderBy(Facing))
        {
            Add(Poly(P(90, V(i), 384), P(90, V(i + 1), 384), P(90, V(i + 1), 444), P(90, V(i), 444)), Shade(i));
            Point L(double t, double y) { var a = P(90, V(i), y); var b = P(90, V(i + 1), y); return new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t); }
            Add(Poly(L(0.1, 389), L(0.9, 389), L(0.9, 439), L(0.1, 439)), 0.85, false, 0.6);
        }
        Prism(112, 444, 460, -1);                   // cap edge, overhanging
        foreach (int i in Enumerable.Range(0, 8).Where(i => Facing(i) > -0.95).OrderBy(i => Math.Sin(V(i) + Turn + 0.39)))
            Add(Poly(P(112, V(i), 460), P(112, V(i + 1), 460), new Point(Cx, Cy - 474)), 0.06 + 0.12 * (Math.Cos(V(i) + 0.39 + Turn - 2.4) + 1) / 2);
        Rail(front: true);
        // floodlights on posts at the left, front and right corners of the railing, switched on: a glow and a beam fading out
        var lamps = new[] { (ang: V(3) + 0.2, dir: 196.0), (ang: Math.PI / 2 - Turn, dir: 112.0), (ang: V(0) - 0.2, dir: 338.0) };
        foreach (var (ang, dir) in lamps)
        {
            var top = P(146, ang, 346); top.Y -= 52;
            double a0 = dir * Math.PI / 180, spread = 0.2, len = 330;
            Point E(double da) => new(top.X + len * Math.Cos(a0 + da), top.Y + len * Math.Sin(a0 + da));
            var fade = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = top, EndPoint = new Point(top.X + len * Math.Cos(a0), top.Y + len * Math.Sin(a0)) };
            fade.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0)); fade.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1));
            c.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse(Poly(top, E(-spread), E(spread))), Fill = ink, Opacity = 0.42, OpacityMask = fade });
        }
        foreach (var (ang, _) in lamps)
        {
            var foot = P(146, ang, 346); var top = new Point(foot.X, foot.Y - 52);
            Add($"M{F(foot)} L{F(top)}", 0, false, 0.85, 2.2);
            var housing = new RectangleGeometry(new Rect(top.X - 13, top.Y - 11, 26, 22), 3, 3);
            c.Children.Add(new System.Windows.Shapes.Path { Data = housing, Fill = bg });
            c.Children.Add(new System.Windows.Shapes.Path { Data = housing, Fill = ink, Opacity = 0.55 });
            var glow = new RadialGradientBrush(Color.FromArgb(255, 0, 0, 0), Color.FromArgb(0, 0, 0, 0));
            c.Children.Add(new System.Windows.Shapes.Path { Data = new EllipseGeometry(top, 30, 26), Fill = ink, Opacity = 0.5, OpacityMask = glow });
            c.Children.Add(new System.Windows.Shapes.Path { Data = new EllipseGeometry(top, 10, 8), Fill = ink, Opacity = 1 });     // the lit lamp face
        }
        return new Viewbox
        {
            Child = c, Stretch = Stretch.Uniform, Opacity = 0.07, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 110, 40, 0), MaxHeight = 680,
        };
    }

    // ------------------------------------------------------------ finding PCs
    private async Task Listen()
    {
        try
        {
            using var u = new UdpClient();
            u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            u.Client.Bind(new IPEndPoint(_local ? IPAddress.Loopback : IPAddress.Any, Agent.BeaconPort));
            while (!_cts.IsCancellationRequested)
            {
                var r = await u.ReceiveAsync(_cts.Token);
                try
                {
                    var b = JsonSerializer.Deserialize<Beacon>(r.Buffer, Agent.Json);
                    if (b is { ProdPlus: 1 } && !string.IsNullOrWhiteSpace(b.Machine) && b.Machine.Length <= 64) Found(b.Machine, r.RemoteEndPoint.Address.ToString(), b.Mac);
                }
                catch (JsonException) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log("Can't listen for PCs: " + ex.GetBaseException().Message + " Add them by IP."); }
    }

    private void Found(string machine, string ip, string? mac)
    {
        var pc = _pcs.FirstOrDefault(p => p.Known.Machine.Equals(machine, StringComparison.OrdinalIgnoreCase)) ?? _pcs.FirstOrDefault(p => p.Known.Ip == ip);
        if (pc == null) { if (_pcs.Count >= 100) return; pc = AddPc(new KnownPc { Machine = machine, Ip = ip, Mac = mac ?? "" }); Save(); _ = Poll(pc); return; }
        // a PC with several adapters sends from each: only switch address when the known one doesn't answer
        if (pc.Known.Ip != ip && !pc.Online) { pc.Known.Ip = ip; Save(); }
        if (!string.IsNullOrEmpty(mac) && pc.Known.Mac != mac) { pc.Known.Mac = mac; Save(); }
    }

    private Pc AddPc(KnownPc k)
    {
        var pc = new Pc { Known = k, Card = new Border { Style = (Style)FindResource("CardStyle"), Width = 420, Padding = new Thickness(16), Margin = new Thickness(8) } };
        _pcs.Add(pc); _panel.Children.Add(pc.Card); Draw(pc);
        return pc;
    }

    private void Save() { if (_local) return; _cfg.Pcs = _pcs.Select(p => p.Known).ToList(); try { File.WriteAllText(ConfigPath, JsonSerializer.Serialize(_cfg, new JsonSerializerOptions { WriteIndented = true })); } catch { } }

    // ------------------------------------------------------------ polling and alerts
    private void Tick()
    {
        foreach (var pc in _pcs.ToList()) _ = Poll(pc);
        _empty.Visibility = _pcs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int on = _pcs.Count(p => p.Online), old = _pcs.Count(p => p.Online && p.State?.Version != _version);
        _summary.Text = $"{on} of {_pcs.Count} PC{(_pcs.Count == 1 ? "" : "s")} online, this is version {_version}" + (old > 0 ? $", {old} on a different version" : "");
        _summary.Foreground = Res(old > 0 ? "Warn" : "Dim");
        _ = ShowRecorder();
    }

    private async Task ShowRecorder()
    {
        var s = await RecorderWindow.Fetch();
        string t = RecorderWindow.Summary(s);
        _rec.Content = t;
        _rec.Foreground = Res(t.Contains('⚠') ? "Bad" : t.Contains('●') ? "Live" : "Text");
    }

    private async Task Poll(Pc pc)
    {
        if (pc.Polling) return;
        pc.Polling = true;
        try
        {
            var s = JsonSerializer.Deserialize<AgentState>(await _http.GetStringAsync($"http://{pc.Known.Ip}:{Agent.Port}/api/agent", _cts.Token), Agent.Json);
            if (s == null) return;
            pc.LastOk = DateTime.UtcNow;
            if (pc.Known.Machine != s.Machine)
            {
                // added by IP: now its name is known (and it may already be in the list)
                var twin = _pcs.FirstOrDefault(p => p != pc && p.Known.Machine == s.Machine);
                if (twin != null) { Remove(pc); return; }
                pc.Known.Machine = s.Machine; Save();
            }
            if (s.Link?.Mac is { Length: 12 } mac && pc.Known.Mac != mac) { pc.Known.Mac = mac; Save(); }
            if (!pc.Online && pc.WasOnline) Log($"{s.Machine} is back online");
            pc.Online = pc.WasOnline = true; pc.WakeAt = null;
            Compare(pc, s);
            pc.State = s;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch
        {
            if (pc.Online && (DateTime.UtcNow - pc.LastOk).TotalSeconds > 6) { pc.Online = false; pc.Feeds.Clear(); pc.HotSince = null; Alert($"{pc.Known.Machine} went offline"); }
        }
        finally { pc.Polling = false; }
        Draw(pc);
        pc.RaisePolled();
    }

    private void Compare(Pc pc, AgentState s)
    {
        string m = s.Machine;
        // what the agent saw: only events newer than the last poll, and nothing from before Sentry+ was opened
        if (pc.Boot == s.Boot)
            foreach (var e in s.Events.Where(e => e.Seq > pc.Seq)) { if (e.Kind is "restarted" or "info") Log($"{m}: {e.Text}"); else Alert($"{m}: {e.Text}"); }
        pc.Boot = s.Boot; pc.Seq = s.Events.Count > 0 ? s.Events.Max(e => e.Seq) : 0;

        var now = new Dictionary<string, int>();
        foreach (var a in s.Apps.Where(a => a.Feeds != null)) foreach (var f in a.Feeds!) now[a.Id + "|" + f.Name] = f.Receivers;
        foreach (var (k, n) in now) if (n == 0 && pc.Feeds.GetValueOrDefault(k) > 0) Alert($"{m}: nothing is receiving “{k[(k.IndexOf('|') + 1)..]}” any more");
        pc.Feeds.Clear(); foreach (var (k, n) in now) pc.Feeds[k] = n;

        pc.Keep("CPU", s.Vitals.Cpu); pc.Keep("RAM", s.Vitals.RamTotalGb > 0 ? 100 * s.Vitals.RamUsedGb / s.Vitals.RamTotalGb : 0); pc.Keep("GPU", s.Vitals.Gpu ?? 0);
        foreach (var a in s.Apps.Where(a => a.Feeds != null))
            foreach (var f in a.Feeds!)
            {
                string key = a.Id + "|" + f.Name;
                if (f.Receivers == 0 || f.Health is not { } h) { pc.SlowPolls.Remove(key); pc.Slow.Remove(key); pc.History.Remove(key); continue; }
                pc.Keep(key, h.Fps);
                if (h.Still || h.Expected <= 0 || h.Fps >= h.Expected * _cfg.LowFpsPercent / 100) { pc.SlowPolls.Remove(key); pc.Slow.Remove(key); continue; }
                // 3 polls in a row: a feed that has just started, or one hiccup, is not an alert
                if ((pc.SlowPolls[key] = pc.SlowPolls.GetValueOrDefault(key) + 1) == 3 && pc.Slow.Add(key)) Alert($"{m}: “{f.Name}” is sending {h.Fps:0.#} frames a second instead of {h.Expected:0.##}");
            }

        bool hot = s.Vitals.Cpu > _cfg.BusyPercent || s.Vitals.Gpu > _cfg.BusyPercent || s.Vitals.RamUsedGb > _cfg.BusyPercent / 100 * s.Vitals.RamTotalGb;
        if (!hot) { pc.HotSince = null; pc.HotWarned = false; }
        else
        {
            pc.HotSince ??= DateTime.UtcNow;
            if (!pc.HotWarned && (DateTime.UtcNow - pc.HotSince.Value).TotalSeconds >= _cfg.BusySeconds) { pc.HotWarned = true; Alert($"{m} has been over {_cfg.BusyPercent:0}% busy for {_cfg.BusySeconds:0} seconds ({VitalsText(s.Vitals)})"); }
        }
        bool full = s.Vitals.DiskFreeGb < _cfg.DiskFreeGb;
        if (full && !pc.DiskWarned) Alert($"{m} has only {s.Vitals.DiskFreeGb:0} GB of disk left");
        pc.DiskWarned = full;
    }

    private void Alert(string text) { _unack.Add(text); Log(text); ShowBanner(); }

    private void Log(string text)
    {
        _log.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}   {text}");
        while (_log.Items.Count > 300) _log.Items.RemoveAt(300);
        if (!_local) try { File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{text}{Environment.NewLine}"); } catch { }
    }

    private void ShowBanner()
    {
        _banner.Visibility = _unack.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_unack.Count > 0) _bannerText.Text = _unack[^1] + (_unack.Count > 1 ? $"   (+{_unack.Count - 1} more, see the log)" : "");
    }

    // ------------------------------------------------------------ actions
    private async Task Send(Pc pc, string path)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{pc.Known.Ip}:{Agent.Port}/api/agent/{path}");
            req.Headers.Add("X-ProdPlus", "1");
            using var r = await _act.SendAsync(req);
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            pc.Message = d.RootElement.GetProperty("message").GetString() ?? "";
        }
        catch (Exception ex) { pc.Message = "Didn't work: " + ex.GetBaseException().Message; }
        Draw(pc);
        _ = Poll(pc);
    }

    private async Task Wake(Pc pc)
    {
        try
        {
            var mac = Convert.FromHexString(pc.Known.Mac);
            var packet = Enumerable.Repeat((byte)0xFF, 6).Concat(Enumerable.Range(0, 16).SelectMany(_ => mac)).ToArray();
            using var u = new UdpClient { EnableBroadcast = true };
            var subnet = IPAddress.Parse(pc.Known.Ip).GetAddressBytes(); if (subnet.Length == 4) subnet[3] = 255;
            foreach (var to in new[] { IPAddress.Broadcast, new IPAddress(subnet) }) await u.SendAsync(packet, new IPEndPoint(to, 9));
            pc.WakeAt = DateTime.UtcNow; pc.Message = "Wake signal sent";
        }
        catch (Exception ex) { pc.Message = "Couldn't send the wake signal: " + ex.Message; }
        Draw(pc);
    }

    private void Remove(Pc pc) { _pcs.Remove(pc); _panel.Children.Remove(pc.Card); Save(); }

    // ------------------------------------------------------------ cards
    private static string VitalsText(Vitals v) => $"CPU {v.Cpu:0}%, RAM {v.RamUsedGb:0.#}/{v.RamTotalGb:0} GB" + (v.Gpu is { } g ? $", GPU {g:0}%" : "") + $", {v.DiskFreeGb:0} GB free";

    private Button Btn(string text, string tip, Func<Task> act)
    {
        var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        b.Click += async (_, _) => { b.IsEnabled = false; try { await act(); } finally { b.IsEnabled = true; } };
        return b;
    }

    private void Draw(Pc pc)
    {
        // redraw only on a real change, so a button isn't replaced under the mouse
        bool wakeHint = !pc.Online && pc.WakeAt is { } w && (DateTime.UtcNow - w).TotalSeconds > 90;
        string sig = JsonSerializer.Serialize(new { pc.Online, pc.Known, pc.Message, wakeHint, v = pc.State?.Version, apps = pc.State?.Apps.Select(a => a with { Feeds = null }) });
        if (sig != pc.Drawn) { pc.Drawn = sig; Build(pc, wakeHint); }
        if (pc.Card.Tag is not (TextBlock vit, TextBlock link) || pc.State is not { } s) return;
        vit.Text = VitalsText(s.Vitals); vit.Foreground = Res(pc.HotWarned || pc.DiskWarned ? "Bad" : "Dim");
        bool slow = s.Link != null && (s.Link.Wifi || s.Link.Mbps < 1000);
        link.Text = s.Link == null ? "No network adapter found"
            : $"{(s.Link.Wifi ? "Wi-Fi" : "Wired")}, {(s.Link.Mbps >= 1000 ? $"{s.Link.Mbps / 1000.0:0.#} Gbps" : $"{s.Link.Mbps} Mbps")}, sending {s.Link.SendMbps:0.#} Mbps" + (slow ? s.Link.Wifi ? "  ⚠ use a cable for NDI" : "  ⚠ slower than 1 Gbps" : "");
        link.Foreground = Res(slow ? "Warn" : "Dim");
    }

    private void Build(Pc pc, bool wakeHint)
    {
        var s = pc.State;
        var stack = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        if (pc.Online) { var b = Btn("Identify", "Show this PC's name on its screens for 5 seconds", () => Send(pc, "identify")); Dock_(head, b, Dock.Right); Dock_(head, Btn("Health", "Feeds being received, with frame rates, and load graphs", () => { OpenHealth(pc); return Task.CompletedTask; }), Dock.Right); }
        else
        {
            Dock_(head, Btn("Remove", "Forget this PC", () => { Remove(pc); return Task.CompletedTask; }), Dock.Right);
            if (pc.Known.Mac.Length == 12) Dock_(head, Btn("Wake", "Send a Wake-on-LAN signal", () => Wake(pc)), Dock.Right);
        }
        var dot = new Ellipse { Width = 11, Height = 11, Margin = new Thickness(0, 0, 10, 0), Fill = Res(pc.Online ? "Live" : "Bad") };
        head.Children.Add(dot);
        var name = new StackPanel();
        name.Children.Add(new TextBlock { Text = pc.Known.Machine, FontSize = 18, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis });
        bool differs = s != null && s.Version != _version;
        bool older = differs && Version.TryParse(s!.Version, out var theirs) && Version.TryParse(_version, out var mine) && theirs < mine;
        name.Children.Add(new TextBlock { Text = pc.Known.Ip + (pc.Online ? $", version {s!.Version}" + (older ? " (older than this PC)" : differs ? " (newer than this PC)" : "") : ", offline"), Foreground = Res(pc.Online && differs ? "Warn" : "Dim"), FontSize = 12 });
        head.Children.Add(name);
        stack.Children.Add(head);

        if (pc.Online && s != null)
        {
            var link = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap }; var vit = new TextBlock { FontSize = 12, Margin = new Thickness(0, 2, 0, 8) };
            stack.Children.Add(link); stack.Children.Add(vit);
            pc.Card.Tag = (vit, link);
            foreach (var a in s.Apps) if (Suite.Apps.FirstOrDefault(x => x.Id == a.Id) is { } info && a.Installed) stack.Children.Add(Row(pc, info, a));
        }
        else pc.Card.Tag = null;
        if (wakeHint) stack.Children.Add(new TextBlock { Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 8, 0, 0), Text = "It hasn't come back. Waking needs “Wake on Magic Packet” turned on in that PC's BIOS and network adapter, and a cable." });
        if (pc.Message.Length > 0) stack.Children.Add(new TextBlock { Text = pc.Message, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 8, 0, 0) });
        pc.Card.Child = stack;
    }

    // ------------------------------------------------------------ Health window
    private void OpenHealth(Pc pc)
    {
        var w = new Window { Owner = this, Title = "Health of " + pc.Known.Machine, Width = 760, Height = 620, Style = (Style)FindResource("DarkWindow"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = Icon };
        var body = new StackPanel { Margin = new Thickness(24, 18, 24, 18) };
        w.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        TextBlock Head(string t) => new() { Text = t, Style = (Style)FindResource("Section"), Margin = new Thickness(0, 0, 0, 8) };
        void Show()
        {
            body.Children.Clear();
            if (!pc.Online || pc.State is not { } s) { body.Children.Add(new TextBlock { Text = pc.Known.Machine + " is offline." }); return; }
            body.Children.Add(Head("Load, last 2 minutes"));
            var load = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 20) };
            foreach (var k in new[] { "CPU", "RAM", "GPU" })
            {
                var l = pc.History.GetValueOrDefault(k) ?? new();
                var p = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
                p.Children.Add(new TextBlock { Text = k == "GPU" && s.Vitals.Gpu == null ? "GPU: not available" : $"{k} {l.LastOrDefault():0}%" }); p.Children.Add(Spark(l, 100, 210, 44, l.LastOrDefault() > _cfg.BusyPercent));
                load.Children.Add(p);
            }
            body.Children.Add(load);
            body.Children.Add(Head("Feeds being received"));
            int n = 0;
            foreach (var a in s.Apps.Where(a => a.Feeds != null))
                foreach (var f in a.Feeds!.Where(f => f.Receivers > 0))
                {
                    n++;
                    string key = a.Id + "|" + f.Name; bool slow = pc.Slow.Contains(key);
                    var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
                    if (f.Health is { Still: false } hh) Dock_(row, Spark(pc.History.GetValueOrDefault(key) ?? new(), Math.Max(1, hh.Expected * 1.1), 180, 40, slow), Dock.Right);
                    var t = new StackPanel();
                    t.Children.Add(new TextBlock { Text = $"{f.Name}, {f.Receivers} receiver{(f.Receivers == 1 ? "" : "s")}", FontWeight = FontWeights.SemiBold });
                    t.Children.Add(new TextBlock { Foreground = Res(slow ? "Bad" : "Dim"), TextWrapping = TextWrapping.Wrap, Text = f.Health is not { } h ? "no frames measured yet"
                        : h.Still ? $"{h.Width}×{h.Height}, {h.Fps:0.#} fps, sends only when the picture changes"
                        // NDI compresses inside its library, so the real bitrate isn't known here: about 1 bit per pixel for moving pictures
                        : $"{h.Width}×{h.Height}, {h.Fps:0.##} of {h.Expected:0.##} fps, jitter {h.JitterMs:0.#} ms, {h.Late} late in 10 s, up to ~{h.Width * (double)h.Height * h.Fps / 1e6:0} Mbps (est.)" });
                    row.Children.Add(t); body.Children.Add(row);
                }
            if (n == 0) body.Children.Add(new TextBlock { Text = "Nothing on the network is receiving a feed from this PC's PPT+, Prompt+ or Timer+.", Style = (Style)FindResource("Hint") });
            body.Children.Add(new TextBlock { Text = $"This PC is sending {s.Link?.SendMbps ?? 0:0.#} Mbps in total (measured). Placeholder+, Interpret+ and Captions+ don't report their feeds.", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 10, 0, 0) });
        }
        pc.Polled += Show; w.Closed += (_, _) => pc.Polled -= Show;
        Show(); w.Show();
    }

    private UIElement Spark(List<double> v, double max, double w, double h, bool bad)
    {
        var line = new Polyline { Stroke = Res(bad ? "Bad" : "Live"), StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round };
        for (int i = 0; i < v.Count; i++) line.Points.Add(new Point(w - (v.Count - 1 - i) * w / 59, 2 + (h - 4) * (1 - Math.Clamp(v[i] / max, 0, 1))));
        return new Border { Background = Res("InputBg"), BorderBrush = Res("Line"), BorderThickness = new Thickness(1), Width = w + 2, Height = h + 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0), Child = new Canvas { Width = w, Height = h, ClipToBounds = true, Children = { line } } };
    }

    private UIElement Row(Pc pc, AppInfo info, AppState a)
    {
        var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
        var more = Btn("⋯", "More", () => Task.CompletedTask);
        var menu = new ContextMenu();
        var auto = new MenuItem { Header = "Restart after a crash", IsCheckable = true, IsChecked = a.AutoRestart };
        auto.Click += async (_, _) => await Send(pc, $"autorestart?app={a.Id}&on={(auto.IsChecked ? 1 : 0)}");
        menu.Items.Add(auto);
        more.Click += (_, _) => { menu.PlacementTarget = more; menu.IsOpen = true; };
        Dock_(row, more, Dock.Right);
        Showstream.Theming.Mode.SetAdvanced(more, true);   // only holds "Restart after a crash"
        Dock_(row, a.Running ? Btn("Stop", $"Close {info.Name} on {pc.Known.Machine}", () => ConfirmStop(pc, info, a)) : Btn("Launch", $"Start {info.Name} on {pc.Known.Machine}", () => Send(pc, "launch?app=" + a.Id)), Dock.Right);
        if (a.Id == "ppt")
            Dock_(row, Btn("Decks", "Open, present and close PowerPoint files on " + pc.Known.Machine, () => { new DecksWindow(this, pc.Known, a).Show(); return Task.CompletedTask; }), Dock.Right);
        if (a.Running && a.RemotePort > 0)
            Dock_(row, Btn("Remote", "Open its web remote", () => { Process.Start(new ProcessStartInfo($"http://{pc.Known.Ip}:{a.RemotePort}/") { UseShellExecute = true }); return Task.CompletedTask; }), Dock.Right);

        row.Children.Add(new Ellipse { Width = 9, Height = 9, Margin = new Thickness(1, 0, 10, 0), Fill = Res(a.Running ? "Live" : "Idle") });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = info.Name, FontWeight = FontWeights.SemiBold });
        if (info.Wip) line.Children.Add(MainWindow.WipBadge(new Thickness(8, 0, 0, 0)));
        if (a.AutoRestart) line.Children.Add(new TextBlock { Text = "↻", ToolTip = "Restarts after a crash", Foreground = Res("Dim"), Margin = new Thickness(8, 0, 0, 0) });
        text.Children.Add(line);
        string sub = !a.Running ? "" : a.Receivers is { } n ? $"{n} receiver{(n == 1 ? "" : "s")}" : "";
        if (a.Ppt is { File.Length: > 0 } p) sub += $"{(sub.Length > 0 ? ", " : "")}{(p.InShow ? "presenting" : "open")}: {p.File}, {p.Slide}/{p.Count}";
        if (sub.Length > 0) text.Children.Add(new TextBlock { Text = sub, ToolTip = sub, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Res(a.Receivers > 0 ? "Live" : "Dim") });
        row.Children.Add(text);
        return row;
    }

    private Task ConfirmStop(Pc pc, AppInfo info, AppState a)
    {
        if ((a.Receivers is null or > 0 || a.Ppt?.InShow == true) &&
            MessageBox.Show(this, $"Close {info.Name} on {pc.Known.Machine}?\n\n" + (a.Ppt?.InShow == true ? "A slide show is running." : a.Receivers > 0 ? "Something is receiving its NDI feed." : "Its NDI feeds will stop."), "Sentry+", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return Task.CompletedTask;
        return Send(pc, "stop?app=" + a.Id);
    }
}
