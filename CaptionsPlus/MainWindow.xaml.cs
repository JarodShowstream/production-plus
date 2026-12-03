using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using CaptionsPlus.Controls;

namespace CaptionsPlus;

public partial class MainWindow : Window
{
    readonly Settings _s = Settings.Load();
    readonly Output _output;
    Session? _session;
    bool _loading = true, _starting;
    readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromMilliseconds(60) };
    readonly DispatcherTimer _sample = new() { Interval = TimeSpan.FromMilliseconds(260) };
    readonly List<(Speaker sp, ProgressBar meter, Border row)> _rows = new();
    List<(string id, string name, int channels)> _devices = new();
    TimeSpan _cpu0; readonly Stopwatch _cpuClock = Stopwatch.StartNew(); double _cpuPct;

    static readonly (string name, int w, int h, int fps)[] Formats =
        { ("1080p, 30 fps", 1920, 1080, 30), ("1080p, 60 fps", 1920, 1080, 60), ("720p, 30 fps", 1280, 720, 30), ("720p, 60 fps", 1280, 720, 60), ("4K UHD, 30 fps", 3840, 2160, 30) };

    public MainWindow()
    {
        InitializeComponent();
        // fit smaller (laptop) screens
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(Width, wa.Width - 20); Height = Math.Min(Height, wa.Height - 20);
        var args = Environment.GetCommandLineArgs();
        int si = Array.IndexOf(args, "--size");     // testing: --size 1280x720
        if (si >= 0 && si + 1 < args.Length && args[si + 1].Split('x') is [var sw, var sh] && double.TryParse(sw, out var w) && double.TryParse(sh, out var h))
        { MinWidth = Math.Min(MinWidth, w); MinHeight = Math.Min(MinHeight, h); Width = w; Height = h; }
        _output = new Output(_s, Session.SourcesFor(_s));
        _output.Preview += bmp => Dispatcher.BeginInvoke(() => PreviewImg.Source = bmp);

        _devices = MultiInput.Devices();
        DeviceBox.Items.Add(new ComboBoxItem { Content = "Default input", Tag = "" });
        foreach (var d in _devices) DeviceBox.Items.Add(new ComboBoxItem { Content = d.name, Tag = d.id });
        foreach (ComboBoxItem it in DeviceBox.Items) if ((string)it.Tag == _s.Device) DeviceBox.SelectedItem = it;
        if (DeviceBox.SelectedIndex < 0) DeviceBox.SelectedIndex = 0;
        foreach (var f in Fonts.SystemFontFamilies.Select(f => f.Source).OrderBy(x => x)) FontBox.Items.Add(f);
        foreach (var f in Formats) FormatBox.Items.Add(f.name);

        AdvBox.IsChecked = _s.Advanced;
        GateSlider.Value = _s.Advanced && _s.Speakers.Count > 0 ? _s.Speakers[0].GateDb : _s.SimpleGateDb;
        ConfirmSlider.Value = _s.Confirm; PauseSlider.Value = _s.PauseSec; ThreadSlider.Value = _s.Threads; GpuBox.IsChecked = _s.Gpu;
        TagsBox.IsChecked = _s.SoundTags; CensorBox.IsChecked = _s.Censor; CensorText.Text = _s.CensorWords; GlossaryText.Text = _s.Glossary;
        (_s.Mode == "popon" ? PopBox : RollBox).IsChecked = true;
        LinesSlider.Value = _s.Lines; CharsSlider.Value = _s.MaxChars; MarginSlider.Value = _s.MarginPct; HoldSlider.Value = _s.HoldSec;
        (_s.Position == "top" ? TopBox : BottomBox).IsChecked = true; (_s.Align == "left" ? LeftBox : CenterBox).IsChecked = true;
        FontBox.SelectedItem = FontBox.Items.Cast<string>().FirstOrDefault(f => f == _s.Font) ?? "Segoe UI";
        BoldBox.IsChecked = _s.Bold; SizeSlider.Value = _s.FontSize; TextColorBox.Hex = _s.TextColor;
        LabelsBox.IsChecked = _s.ShowLabels; ColorTextBox.IsChecked = _s.ColorText;
        OutlineSlider.Value = _s.OutlineWidth; OutlineColorBox.Hex = _s.OutlineColor;
        ShadowBox.IsChecked = _s.Shadow; ShadowColorBox.Hex = _s.ShadowColor; ShadowOffSlider.Value = _s.ShadowOffset; ShadowSoftSlider.Value = _s.ShadowSoft; ShadowOpSlider.Value = _s.ShadowOpacity * 100;
        (_s.Box == "none" ? BoxNone : _s.Box == "lines" ? BoxLines : BoxBlock).IsChecked = true;
        BoxColorBox.Hex = _s.BoxColor; BoxOpSlider.Value = _s.BoxOpacity * 100; RadiusSlider.Value = _s.BoxRadius; PadSlider.Value = _s.BoxPadding; FullWidthBox.IsChecked = _s.BoxFullWidth;
        NdiNameBox.Text = _s.NdiName;
        FormatBox.SelectedIndex = Math.Max(0, Array.FindIndex(Formats, f => f.w == _s.Width && f.fps == _s.Fps));
        FillChannels(); BuildRows();
        _loading = false;
        UpdateUi();

        _cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        _ui.Tick += (_, _) => Tick(); _ui.Start();
        _sample.Tick += (_, _) => SampleTick();
        Closing += (_, _) => { _s.Save(); _session?.Dispose(); _output.Dispose(); };
        if (Environment.GetCommandLineArgs().Contains("--sample")) Loaded += (_, _) => Sample_Click(this, new RoutedEventArgs());
    }

    // ------------------------------------------------------------ input

    int DeviceChannels()
    {
        var id = (DeviceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (id == "") try { id = new NAudio.CoreAudioApi.MMDeviceEnumerator().GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Console).ID; } catch { }
        var d = _devices.FirstOrDefault(x => x.id == id);
        return Math.Max(1, d.channels);
    }

    void Device_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _s.Device = (DeviceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        FillChannels(); BuildRows();
        Any_Changed(sender, e);
    }

    void FillChannels()
    {
        int n = DeviceChannels();
        bool was = _loading; _loading = true;
        ChanBox.Items.Clear();
        ChanBox.Items.Add(n > 1 ? $"All {n} channels mixed" : "The input");
        for (int i = 1; i <= n && n > 1; i++) ChanBox.Items.Add($"Channel {i} only");
        ChanBox.SelectedIndex = Math.Clamp(_s.SimpleChannel, 0, ChanBox.Items.Count - 1);
        DeviceInfo.Text = n > 2 ? $"{n} channels — each can be its own speaker." :
            $"Windows reports {n} channel{(n == 1 ? "" : "s")} for this device. If your mixer has more, set its USB channel count in the mixer's driver/control panel.";
        _loading = was;
    }

    void BuildRows()
    {
        SpeakerList.Children.Clear(); _rows.Clear();
        int n = DeviceChannels();
        foreach (var sp in _s.Speakers)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var w in new[] { 34.0, 92, -1, 46, 56, 34 }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });
            var on = new CheckBox { IsChecked = sp.Enabled, Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Caption this speaker" };
            var ch = new ComboBox { Margin = new Thickness(0, 0, 6, 0) };
            for (int i = 1; i <= Math.Max(n, sp.Channel); i++) ch.Items.Add($"Ch {i}");
            ch.SelectedIndex = sp.Channel - 1;
            var name = new TextBox { Text = sp.Label, Margin = new Thickness(0, 0, 6, 0), ToolTip = "Name shown on the captions" };
            var col = new ColorPicker { Hex = sp.Color, VerticalAlignment = VerticalAlignment.Center };
            var meter = new ProgressBar { Height = 8, Maximum = 1, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("Live") };
            var del = new Button { Content = "✕", Padding = new Thickness(0, 4, 0, 4), ToolTip = "Remove" };
            on.Click += (_, _) => { sp.Enabled = on.IsChecked == true; Changed(); };
            ch.SelectionChanged += (_, _) => { sp.Channel = ch.SelectedIndex + 1; Changed(); };
            name.LostFocus += (_, _) => { sp.Label = name.Text.Trim(); Changed(); };
            col.ColorChanged += (_, _) => { sp.Color = col.Hex; Changed(); };
            del.Click += (_, _) => { _s.Speakers.Remove(sp); BuildRows(); Changed(); };
            Grid.SetColumn(ch, 1); Grid.SetColumn(name, 2); Grid.SetColumn(col, 3); Grid.SetColumn(meter, 4); Grid.SetColumn(del, 5);
            g.Children.Add(on); g.Children.Add(ch); g.Children.Add(name); g.Children.Add(col); g.Children.Add(meter); g.Children.Add(del);
            var border = new Border { Child = g, Padding = new Thickness(4, 2, 4, 2) };
            SpeakerList.Children.Add(border);
            _rows.Add((sp, meter, border));
        }
        void Changed() { if (_loading) return; _s.Save(); _output.Configure(_s, Session.SourcesFor(_s)); RestartHint(); }
    }

    void AddSpeaker_Click(object sender, RoutedEventArgs e)
    {
        string[] colours = { "#FFD60A", "#5AC8FA", "#30D158", "#FF9F0A", "#FF6FD8", "#BF5AF2", "#FFFFFF", "#FF453A" };
        int next = _s.Speakers.Count == 0 ? 1 : Math.Min(DeviceChannels(), _s.Speakers.Max(x => x.Channel) + 1);
        _s.Speakers.Add(new Speaker { Channel = next, Label = $"SPEAKER {_s.Speakers.Count + 1}", Color = colours[_s.Speakers.Count % colours.Length], GateDb = GateSlider.Value });
        BuildRows(); _s.Save(); _output.Configure(_s, Session.SourcesFor(_s)); RestartHint();
    }

    void Any_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.Device = (DeviceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _s.Advanced = AdvBox.IsChecked == true;
        _s.SimpleChannel = Math.Max(0, ChanBox.SelectedIndex);
        _s.SimpleGateDb = GateSlider.Value; foreach (var sp in _s.Speakers) sp.GateDb = GateSlider.Value;
        _s.Confirm = (int)ConfirmSlider.Value; _s.PauseSec = Math.Round(PauseSlider.Value, 1); _s.Threads = (int)ThreadSlider.Value; _s.Gpu = GpuBox.IsChecked == true;
        _s.SoundTags = TagsBox.IsChecked == true; _s.Censor = CensorBox.IsChecked == true; _s.CensorWords = CensorText.Text; _s.Glossary = GlossaryText.Text;
        _s.Save();
        _output.Configure(_s, Session.SourcesFor(_s));
        UpdateUi(); RestartHint();
    }

    void RestartHint() { if (_session != null) StatusText.Text = "Changes to audio, accuracy and words apply when you stop and start captions."; }

    // ------------------------------------------------------------ style (live)

    void Style_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.Mode = PopBox.IsChecked == true ? "popon" : "rollup";
        _s.Lines = (int)LinesSlider.Value; _s.MaxChars = (int)CharsSlider.Value; _s.MarginPct = MarginSlider.Value; _s.HoldSec = HoldSlider.Value;
        _s.Position = TopBox.IsChecked == true ? "top" : "bottom"; _s.Align = LeftBox.IsChecked == true ? "left" : "center";
        _s.Font = FontBox.SelectedItem as string ?? "Segoe UI"; _s.Bold = BoldBox.IsChecked == true; _s.FontSize = SizeSlider.Value; _s.TextColor = TextColorBox.Hex;
        _s.ShowLabels = LabelsBox.IsChecked == true; _s.ColorText = ColorTextBox.IsChecked == true;
        _s.OutlineWidth = OutlineSlider.Value; _s.OutlineColor = OutlineColorBox.Hex;
        _s.Shadow = ShadowBox.IsChecked == true; _s.ShadowColor = ShadowColorBox.Hex; _s.ShadowOffset = ShadowOffSlider.Value; _s.ShadowSoft = ShadowSoftSlider.Value; _s.ShadowOpacity = ShadowOpSlider.Value / 100;
        _s.Box = BoxNone.IsChecked == true ? "none" : BoxLines.IsChecked == true ? "lines" : "block";
        _s.BoxColor = BoxColorBox.Hex; _s.BoxOpacity = BoxOpSlider.Value / 100; _s.BoxRadius = RadiusSlider.Value; _s.BoxPadding = PadSlider.Value; _s.BoxFullWidth = FullWidthBox.IsChecked == true;
        var name = NdiNameBox.Text.Trim(); _s.NdiName = name.Length > 0 ? name : "Captions+";
        if (FormatBox.SelectedIndex >= 0) { var f = Formats[FormatBox.SelectedIndex]; _s.Width = f.w; _s.Height = f.h; _s.Fps = f.fps; }
        _s.Save();
        _output.Configure(_s, _session?.Sources ?? Session.SourcesFor(_s));
        UpdateUi();
    }

    void UpdateUi()
    {
        SimplePanel.Visibility = _s.Advanced ? Visibility.Collapsed : Visibility.Visible;
        AdvPanel.Visibility = _s.Advanced ? Visibility.Visible : Visibility.Collapsed;
        GateVal.Text = $"{GateSlider.Value:0} dB";
        ConfirmText.Text = (int)ConfirmSlider.Value switch
        {
            1 => "Fastest: a word appears once two readings agree on it (usually 1–1.5 s behind speech).",
            2 => "Balanced: three readings must agree (usually 1.5–2 s behind speech).",
            3 => "Careful: four readings must agree (usually 2–3 s behind speech).",
            _ => "Most accurate, least CPU: each phrase appears when the speaker pauses.",
        };
        PauseVal.Text = $"{PauseSlider.Value:0.0} s"; ThreadVal.Text = $"{ThreadSlider.Value:0}";
        LinesVal.Text = $"{LinesSlider.Value:0}"; CharsVal.Text = $"{CharsSlider.Value:0}"; MarginVal.Text = $"{MarginSlider.Value:0.#}%"; HoldVal.Text = $"{HoldSlider.Value:0} s";
        SizeVal.Text = $"{SizeSlider.Value:0}"; OutlineVal.Text = $"{OutlineSlider.Value:0.#}";
        ShadowOffVal.Text = $"{ShadowOffSlider.Value:0.#}"; ShadowSoftVal.Text = $"{ShadowSoftSlider.Value:0}"; ShadowOpVal.Text = $"{ShadowOpSlider.Value:0}%";
        BoxOpVal.Text = $"{BoxOpSlider.Value:0}%"; RadiusVal.Text = $"{RadiusSlider.Value:0}"; PadVal.Text = $"{PadSlider.Value:0}";
    }

    // ------------------------------------------------------------ start / stop

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_starting) return;
        if (_session != null) { Stop(); return; }
        _starting = true; StartBtn.IsEnabled = false;
        StopSample();
        StatusText.Text = ""; StateText.Text = "Starting…"; StateLight.Fill = (Brush)FindResource("Warn");
        try
        {
            var cfg = _s.Clone();
            _output.Board.Clear();
            _output.Configure(cfg, Session.SourcesFor(cfg));
            _session = await Session.Start(cfg, _output.Board, () => MultiInput.FromDevice(cfg.Device), st => Dispatcher.BeginInvoke(() => StateText.Text = st));
            StartBtn.Content = "■  Stop captions"; StartBtn.Background = new SolidColorBrush(Color.FromRgb(0x7A, 0x18, 0x18)); StartBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            StateText.Text = "Captioning"; StateLight.Fill = (Brush)FindResource("Live");
            if (_session.Input.Channels > 0) DeviceInfo.Text = _session.Input.Description;
        }
        catch (Exception ex) { Log.Write("Start", ex); StatusText.Text = ex.Message; Stop(); }
        finally { _starting = false; StartBtn.IsEnabled = true; }
    }

    void Stop()
    {
        _session?.Dispose(); _session = null;
        StartBtn.Content = "▶  Start captions"; StartBtn.Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x7A, 0x33)); StartBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0xD9, 0x4A));
        StateText.Text = "Stopped"; StateLight.Fill = (Brush)FindResource("Idle");
        if (StatusText.Text.StartsWith("Changes to audio")) StatusText.Text = "";
    }

    void Clear_Click(object sender, RoutedEventArgs e) => _output.Board.Clear();

    // ------------------------------------------------------------ sample captions (for styling without audio)

    static readonly string[][] SampleScript =
    {
        "Good evening everyone, and welcome to the show. Tonight we're live from the main stage.".Split(' '),
        "Thanks for having me. It's great to be here with such a full room.".Split(' '),
        new[] { "[APPLAUSE]" },
        "Let's start with the big announcement everyone has been waiting for.".Split(' '),
    };
    int _sLine, _sWord;

    void Sample_Click(object sender, RoutedEventArgs e)
    {
        if (!_sample.IsEnabled)
        {
            if (_session != null) { StatusText.Text = "Sample captions are for styling while captions are stopped."; return; }
            _output.Board.Clear(); _sLine = 0; _sWord = 0; _sample.Start();
            SampleBtn.Content = "■  Stop sample";
        }
        else { StopSample(); _output.Board.Clear(); }
    }

    void StopSample() { _sample.Stop(); SampleBtn.Content = "Sample captions"; }

    void SampleTick()
    {
        var src = Session.SourcesFor(_s);
        var line = SampleScript[_sLine % SampleScript.Length];
        var w = line[_sWord];
        _output.Board.Add(Math.Min(_sLine % 2, src.Count - 1), new List<Word> { new(w, w.StartsWith('[')) });
        if (++_sWord >= line.Length) { _output.Board.PhraseEnded(_sLine % 2); _sWord = 0; _sLine++; _sample.Interval = TimeSpan.FromMilliseconds(900); }
        else _sample.Interval = TimeSpan.FromMilliseconds(260);
    }

    // ------------------------------------------------------------ meters and stats

    void Tick()
    {
        var cap = _session?.Captioner;
        float Level(int i) => cap == null || i >= cap.LevelsDb.Length ? 0 : (float)Math.Clamp((cap.LevelsDb[i] + 70) / 60.0, 0, 1);
        if (!_s.Advanced) SimpleMeter.Value = Level(0);
        else
        {
            var src = _session?.Sources;
            int si = 0;
            foreach (var (sp, meter, row) in _rows)
            {
                if (!sp.Enabled) { meter.Value = 0; row.Background = Brushes.Transparent; continue; }
                meter.Value = Level(si);
                row.Background = cap != null && cap.ActiveSource == si ? (Brush)FindResource("Selected") : Brushes.Transparent;
                si++;
            }
        }
        if (_cpuClock.Elapsed.TotalSeconds >= 1)
        {
            var now = Process.GetCurrentProcess().TotalProcessorTime;
            _cpuPct = (now - _cpu0).TotalSeconds / _cpuClock.Elapsed.TotalSeconds / Environment.ProcessorCount * 100;
            _cpu0 = now; _cpuClock.Restart();
            var (name, rx, frames) = _output.Status();
            OutputText.Text = $"NDI output, {name}, {(rx == 0 ? "no receivers" : rx == 1 ? "1 receiver" : rx + " receivers")}" + (_output.Error.Length > 0 ? ", " + _output.Error : "");
            StatsText.Text = cap == null ? $"CPU {_cpuPct:0.0}%" :
                $"CPU {_cpuPct:0.0}%, captions {cap.LastLatency:0.0}s behind the audio read, speech engine on the {(cap.OnGpu ? "graphics card" : "CPU")} at {(cap.AudioSec > 0 ? cap.DecodeSec / cap.AudioSec * 100 : 0):0}% of real time, render {_output.RenderMs:0} ms";
        }
    }
}
