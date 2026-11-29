using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CamPlus.Ndi;

namespace CamPlus;

public partial class MainWindow : Window
{
    readonly Settings _s = Settings.Load();
    Engine? _engine;
    bool _loading = true;
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    readonly DispatcherTimer _status = new() { Interval = TimeSpan.FromSeconds(1) };

    sealed class CamCard
    {
        public Border Root = null!;
        public CheckBox On = null!;
        public TextBox Name = null!, Label = null!;
        public Image Preview = null!;
        public TextBlock Rx = null!;
    }
    readonly List<CamCard> _cards = new();

    public MainWindow()
    {
        InitializeComponent();
        for (int i = 1; i <= Settings.MaxCams; i++) CamCount.Items.Add(new ComboBoxItem { Content = i.ToString(), Tag = i });
        for (int i = 0; i < Settings.MaxCams; i++) _cards.Add(BuildCard(i));
        LoadUi();
        _loading = false;
        RefreshPreviews();

        _debounce.Tick += (_, _) => { _debounce.Stop(); ApplyNow(); };
        _status.Tick += (_, _) => UpdateStatus();
        SourceInitialized += (_, _) => UseDarkTitleBar();
        Loaded += (_, _) => Start();
        Closing += (_, _) => { _status.Stop(); ReadUi(); _s.Save(); _engine?.Dispose(); };
    }

    void Start()
    {
        if (!NdiLib.Initialize(out var err))
        {
            NdiStatus.Text = "NDI Runtime missing";
            NdiDot.Fill = (Brush)FindResource("Bad");
            ErrorText.Text = err;
            return;
        }
        _engine = new Engine(_s);
        ApplyNow();
        _status.Start();
    }

    // ------------------------------------------------------------ cards
    CamCard BuildCard(int i)
    {
        var c = new CamCard();
        c.Preview = new Image { Stretch = Stretch.Uniform };
        var frame = new Border
        {
            CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = c.Preview,
            BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1)
        };

        c.On = new CheckBox { VerticalAlignment = VerticalAlignment.Center, ToolTip = "Send this camera" };
        c.On.Checked += Any_Changed; c.On.Unchecked += Any_Changed;
        c.Name = new TextBox { VerticalAlignment = VerticalAlignment.Center, ToolTip = "NDI source name" };
        c.Name.TextChanged += Any_Changed;
        c.Label = new TextBox { Width = 76, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, ToolTip = "Number or text shown on the placeholder" };
        c.Label.TextChanged += Any_Changed;

        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(c.On, Dock.Left);
        DockPanel.SetDock(c.Label, Dock.Right);
        c.On.Margin = new Thickness(0, 0, 4, 0);
        row.Children.Add(c.On);
        row.Children.Add(c.Label);
        row.Children.Add(c.Name);

        c.Rx = new TextBlock { FontSize = 11.5, Text = "off" };
        var badge = new Border { Style = (Style)FindResource("Badge"), Child = c.Rx, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 8, 8) };
        var top = new Grid();
        top.Children.Add(frame);
        top.Children.Add(badge);

        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(row);

        c.Root = new Border { Style = (Style)FindResource("CardStyle"), Padding = new Thickness(12), Width = 280, Margin = new Thickness(0, 0, 12, 12), Child = stack };
        CamPanel.Children.Add(c.Root);
        return c;
    }

    static DrawingImage Vector(Action<DrawingContext> draw, double w, double h)
    {
        var dg = new DrawingGroup();
        using (var dc = dg.Open())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
            draw(dc);
            dc.Pop();
        }
        var img = new DrawingImage(dg); img.Freeze();
        return img;
    }

    void RefreshPreviews()
    {
        double w = 1920, h = 1080;
        string style = _s.Style;
        for (int i = 0; i < _cards.Count; i++)
        {
            var c = _cards[i];
            c.Root.Visibility = i < _s.CamCount ? Visibility.Visible : Visibility.Collapsed;
            string label = _s.Cam(i).Label, nm = _s.Cam(i).Name.Trim();
            c.Preview.Source = Vector(dc => Painter.Camera(dc, w, h, label, style, nm), w, h);
            c.Root.Opacity = _s.Cam(i).Enabled ? 1 : 0.5;
        }
        string name = _s.TestName, pat = _s.TestPattern, fmt = Painter.FormatText(_s.Width, _s.Height, _s.FrameRateN, _s.FrameRateD);
        bool phil = pat == "phil";
        TestMotion.IsEnabled = ToneFreq.IsEnabled = ToneIdent.IsEnabled = !phil;
        ToneOn.Content = phil ? "Music" : "Line-up tone";
        TestHint.Text = phil
            ? "PHIL dances to his own music in a perfect 8-second loop (4 bars at 120 BPM) at full frame rate. The music is original and free to use. Level sets the music level."
            : "Low bandwidth updates the clock once a second; switch to full frame rate only when you need to check motion or lip-sync. Tone level uses the NDI reference: −20 dBFS = +4 dBu.";
        if (phil)
        {
            try { TestPreview.Source = PhilLoop.Shared.Thumbnail(60); } catch { TestPreview.Source = null; }
            return;
        }
        TestPreview.Source = Vector(dc =>
        {
            Painter.Bars(dc, w, h, pat);
            Painter.TestOverlay(dc, w, h, name, fmt, DateTime.Today.AddHours(12), (double)_s.FrameRateN / _s.FrameRateD, 0.5, _s.TestMotion == "full");
        }, w, h);
    }

    // ------------------------------------------------------------ settings <-> UI
    static void Select(ComboBox box, string tag)
    {
        foreach (ComboBoxItem it in box.Items)
            if (string.Equals(it.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase)) { box.SelectedItem = it; return; }
        box.SelectedIndex = 0;
    }
    static string Tag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    void LoadUi()
    {
        Select(CamCount, _s.CamCount.ToString());
        Select(StyleBox, _s.Style);
        for (int i = 0; i < _cards.Count; i++)
        {
            var cfg = _s.Cam(i);
            _cards[i].On.IsChecked = cfg.Enabled;
            _cards[i].Name.Text = cfg.Name;
            _cards[i].Label.Text = cfg.Label;
        }
        TestOn.IsChecked = _s.TestEnabled;
        TestName.Text = _s.TestName;
        Select(TestPattern, _s.TestPattern);
        Select(TestMotion, _s.TestMotion);
        ToneOn.IsChecked = _s.ToneEnabled;
        Select(ToneFreq, ((int)_s.ToneFreq).ToString());
        ToneLevel.Value = _s.ToneLevelDb;
        ToneIdent.IsChecked = _s.ToneIdent;
        Select(ResBox, $"{_s.Width}x{_s.Height}");
        Select(FpsBox, $"{_s.FrameRateN}/{_s.FrameRateD}");
        UpdateLabels();
    }

    void ReadUi()
    {
        _s.CamCount = CamCount.SelectedItem is ComboBoxItem { Tag: int n } ? n : 6;
        _s.Style = Tag(StyleBox) is { Length: > 0 } st ? st : "brand";
        for (int i = 0; i < _cards.Count; i++)
        {
            var cfg = _s.Cam(i);
            cfg.Enabled = _cards[i].On.IsChecked == true;
            cfg.Name = _cards[i].Name.Text;
            cfg.Label = _cards[i].Label.Text;
        }
        _s.TestEnabled = TestOn.IsChecked == true;
        _s.TestName = TestName.Text;
        _s.TestPattern = Tag(TestPattern) is { Length: > 0 } p ? p : "smpte";
        _s.TestMotion = Tag(TestMotion) is { Length: > 0 } m ? m : "low";
        _s.ToneEnabled = ToneOn.IsChecked == true;
        _s.ToneFreq = double.TryParse(Tag(ToneFreq), out var f) ? f : 1000;
        _s.ToneLevelDb = Math.Round(ToneLevel.Value);
        _s.ToneIdent = ToneIdent.IsChecked == true;
        var res = Tag(ResBox).Split('x');
        if (res.Length == 2 && int.TryParse(res[0], out var w) && int.TryParse(res[1], out var h)) { _s.Width = w; _s.Height = h; }
        var fr = Tag(FpsBox).Split('/');
        if (fr.Length == 2 && int.TryParse(fr[0], out var fn) && int.TryParse(fr[1], out var fd)) { _s.FrameRateN = fn; _s.FrameRateD = fd; }
        UpdateLabels();
    }

    void UpdateLabels() => ToneLevelVal.Text = $"{ToneLevel.Value:0} dBFS";

    void Any_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ReadUi();
        RefreshPreviews();
        _debounce.Stop(); _debounce.Start();
    }

    void AllOn_Click(object sender, RoutedEventArgs e) => SetAll(true);
    void AllOff_Click(object sender, RoutedEventArgs e) => SetAll(false);
    void SetAll(bool on)
    {
        _loading = true;
        for (int i = 0; i < _s.CamCount; i++) _cards[i].On.IsChecked = on;
        _loading = false;
        Any_Changed(this, new RoutedEventArgs());
    }

    void ApplyNow()
    {
        _s.Save();
        if (_engine == null) return;
        Cursor = System.Windows.Input.Cursors.AppStarting;
        try { _engine.Apply(_s); }
        finally { Cursor = null; }
        UpdateStatus();
    }

    void CamScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double avail = CamScroll.ViewportWidth > 0 ? CamScroll.ViewportWidth : e.NewSize.Width - 12;
        avail += 12; // card right margin
        int cols = Math.Max(1, (int)(avail / 250));
        double w = Math.Floor(avail / cols - 12);
        foreach (var c in _cards) c.Root.Width = w;
    }

    // ------------------------------------------------------------ status
    void UpdateStatus()
    {
        if (_engine == null) return;
        var live = _engine.Live;
        int receivers = 0;
        string Rx(string name, bool enabled)
        {
            if (!enabled) return "off";
            if (!live.TryGetValue(name.Trim(), out var src)) return "error";
            int n = src.Connections; receivers += n;
            return n == 0 ? "live" : $"● {n} rx";
        }
        for (int i = 0; i < _s.CamCount; i++) _cards[i].Rx.Text = Rx(_s.Cam(i).Name, _s.Cam(i).Enabled);
        TestRx.Text = Rx(_s.TestName, _s.TestEnabled);

        NdiStatus.Text = live.Count == 0 ? "No sources" : $"{live.Count} NDI source{(live.Count == 1 ? "" : "s")} live · {receivers} receiver{(receivers == 1 ? "" : "s")}";
        NdiDot.Fill = (Brush)FindResource(live.Count == 0 ? "Idle" : "Live");
        ErrorText.Text = _engine.LastError;
    }

    // ------------------------------------------------------------ chrome
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    void UseDarkTitleBar()
    {
        var h = new WindowInteropHelper(this).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
        int caption = 0x00110E0E;
        DwmSetWindowAttribute(h, 35, ref caption, 4);
    }

    // ------------------------------------------------------------ save as video
    async void SavePhil_Click(object sender, RoutedEventArgs e)
    {
        if (!PhilLoop.Available) { SaveStatus.Text = "The PHIL loop isn't installed with this copy of Placeholder+."; return; }
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = "Save the PHIL loop", FileName = "PHIL dance loop.mp4", Filter = "MP4 video|*.mp4" };
        if (dlg.ShowDialog(this) != true) return;
        await Export(dlg.FileName, p => VideoExport.SavePhil(dlg.FileName, 8, p));
    }

    async void SaveBars_Click(object sender, RoutedEventArgs e)
    {
        string pat = _s.TestPattern == "phil" ? "smpte" : _s.TestPattern;
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = "Save bars and tone", FileName = $"Bars and tone {_s.Width}x{_s.Height}.mp4", Filter = "MP4 video|*.mp4" };
        if (dlg.ShowDialog(this) != true) return;
        var s = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(_s))!;
        s.TestPattern = pat;
        await Export(dlg.FileName, p => VideoExport.SaveBars(dlg.FileName, s, 60, p));
    }

    async Task Export(string path, Action<IProgress<double>> work)
    {
        SavePhilBtn.IsEnabled = SaveBarsBtn.IsEnabled = false;
        var progress = new Progress<double>(f => SaveStatus.Text = $"Saving… {f:P0}");
        string? error = null;
        var done = new TaskCompletionSource();
        var t = new Thread(() => { try { work(progress); } catch (Exception ex) { error = ex.Message; } finally { done.SetResult(); } });
        t.SetApartmentState(ApartmentState.STA);   // WPF imaging + Media Foundation
        t.IsBackground = true; t.Start();
        await done.Task;
        SaveStatus.Text = error == null ? $"Saved {Path.GetFileName(path)} ({new FileInfo(path).Length / 1048576.0:0.0} MB)." : "Couldn't save the video: " + error;
        SavePhilBtn.IsEnabled = SaveBarsBtn.IsEnabled = true;
    }
}
