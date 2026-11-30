using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace InterpretPlus;

public sealed class Row
{
    public required TranscriptEntry E;
    public string TimeText => E.Start.ToString(@"hh\:mm\:ss");
    public string LangText => E.Lang.ToUpperInvariant();
    public Brush LangBrush => E.Lang == "fr" ? new SolidColorBrush(Color.FromRgb(0x3B, 0x5B, 0xFF)) : new SolidColorBrush(Color.FromRgb(0x8A, 0x5C, 0xFF));
    public string Text => E.Text;
    public string Translation => E.Translation;
}

public partial class MainWindow : Window
{
    readonly Settings _s = Settings.Load();
    readonly ObservableCollection<Row> _rows = new();
    readonly List<TranscriptEntry> _all = new();
    readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromMilliseconds(50) };
    bool _loading = true;
    IEngine? _engine; Pipeline? _pipe; FloorInput? _input;
    DateTime _started;

    public MainWindow()
    {
        InitializeComponent();
        TranscriptList.ItemsSource = _rows;
        foreach (var (id, name) in Devices.Inputs()) InBox.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        foreach (var box in new[] { OutEnBox, OutFrBox, OutSoloBox })
            foreach (var (id, name) in Devices.Outputs()) box.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        Select(InBox, _s.InputDevice); Select(OutEnBox, _s.OutEn); Select(OutFrBox, _s.OutFr); Select(OutSoloBox, _s.OutSolo);
        (_s.InputKind == "device" ? SrcDevice : SrcFile).IsChecked = true;
        FileBox.Text = _s.InputFile; LoopBox.IsChecked = _s.LoopFile;
        EngLocal.IsChecked = true; LookSlider.Value = _s.LookaheadSec; GlossaryBox.Text = _s.Glossary;
        SplitBox.IsChecked = _s.SoloSplit;
        _loading = false; UpdateUi();
        _ui.Tick += (_, _) => Tick(); _ui.Start();
        Closing += (_, _) => { Stop(); _s.Save(); };
    }

    static void Select(ComboBox box, string id)
    {
        foreach (ComboBoxItem it in box.Items) if ((string)it.Tag == id) { box.SelectedItem = it; return; }
        box.SelectedIndex = 0;
    }
    static string Id(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    void Any_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.InputKind = SrcDevice.IsChecked == true ? "device" : "file";
        _s.InputDevice = Id(InBox); _s.OutEn = Id(OutEnBox); _s.OutFr = Id(OutFrBox); _s.OutSolo = Id(OutSoloBox);
        _s.LoopFile = LoopBox.IsChecked == true; _s.LookaheadSec = Math.Round(LookSlider.Value, 1);
        _s.Glossary = GlossaryBox.Text; _s.Engine = EngCloud.IsChecked == true ? "cloud" : "local";
        _s.Save(); UpdateUi();
    }

    void UpdateUi()
    {
        bool file = SrcFile.IsChecked == true;
        FileRow.Visibility = LoopBox.Visibility = file ? Visibility.Visible : Visibility.Collapsed;
        InBox.Visibility = file ? Visibility.Collapsed : Visibility.Visible;
        LookVal.Text = $"{LookSlider.Value:0.0} s";
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Filter = "Audio|*.wav;*.mp3;*.m4a;*.flac;*.wma|All files|*.*" };
        if (d.ShowDialog(this) == true) { FileBox.Text = _s.InputFile = d.FileName; _s.Save(); }
    }

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_pipe != null) { Stop(); return; }
        StartBtn.IsEnabled = false;
        try
        {
            StatusText.Text = "";
            _engine = new LocalEngine(string.IsNullOrEmpty(_s.PackDir) ? LocalEngine.DefaultPack() : _s.PackDir);
            _engine.Status += st => Dispatcher.BeginInvoke(() => EngineText.Text = st);
            EngineLight.Fill = (Brush)FindResource("Warn");
            await _engine.Start();
            _pipe = new Pipeline(_s, _engine);
            _pipe.Transcript += t => Dispatcher.BeginInvoke(() => { _all.Add(t); _rows.Add(new Row { E = t }); TranscriptList.ScrollIntoView(_rows[^1]); });
            Solo_Click(this, new RoutedEventArgs()); Mute_Changed(this, new RoutedEventArgs());
            _input = _s.InputKind == "device" ? FloorInput.FromDevice(_s.InputDevice) : FloorInput.FromFile(_s.InputFile, _s.LoopFile);
            _pipe.Start(_input);
            _started = DateTime.Now;
            StartBtn.Content = "■  STOP"; StartBtn.Background = new SolidColorBrush(Color.FromRgb(0x7A, 0x18, 0x18));
            EngineLight.Fill = (Brush)FindResource("Live");
        }
        catch (Exception ex) { StatusText.Text = ex.Message; Stop(); }
        finally { StartBtn.IsEnabled = true; }
    }

    void Stop()
    {
        _input?.Dispose(); _input = null;
        _pipe?.Dispose(); _pipe = null;
        _engine?.Dispose(); _engine = null;
        StartBtn.Content = "▶  START"; StartBtn.Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x7A, 0x33));
        EngineLight.Fill = (Brush)FindResource("Idle"); EngineText.Text = "Stopped";
    }

    void Mute_Changed(object sender, RoutedEventArgs e)
    {
        if (_pipe == null) return;
        _pipe.En.Out.Mute = MuteEn.IsChecked == true; _pipe.Fr.Out.Mute = MuteFr.IsChecked == true;
    }

    void Solo_Click(object sender, RoutedEventArgs e)
    {
        _s.SoloSplit = SplitBox.IsChecked == true;
        if (_pipe == null) return;
        _pipe.SoloFloor = SoloFloor.IsChecked == true; _pipe.SoloEn = SoloEn.IsChecked == true; _pipe.SoloFr = SoloFr.IsChecked == true;
        _pipe.SoloSplit = _s.SoloSplit;
    }

    void Tick()
    {
        var p = _pipe;
        FloorMeterBar.Value = p?.FloorMeter.Peak ?? 0;
        EnMeter.Value = p?.En.Out.Peak ?? 0; FrMeter.Value = p?.Fr.Out.Peak ?? 0;
        SoloL.Value = p?.SoloPeakL ?? 0; SoloR.Value = p?.SoloPeakR ?? 0;
        var live = (Brush)FindResource("Live"); var idle = (Brush)FindResource("Idle"); var bad = (Brush)FindResource("Bad");
        EnLight.Fill = p == null ? idle : MuteEn.IsChecked == true ? bad : live;
        FrLight.Fill = p == null ? idle : MuteFr.IsChecked == true ? bad : live;
        DelayText.Text = p == null ? "" : $"Translation delay: last {p.LastDelay:0.0} s · average {p.AvgDelay:0.0} s · {_all.Count} segments · running {DateTime.Now - _started:hh\\:mm\\:ss}";
    }

    void Clear_Click(object sender, RoutedEventArgs e) { _rows.Clear(); _all.Clear(); }

    void ExportTxt_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.SaveFileDialog { FileName = $"Interpret+ transcript {DateTime.Now:yyyy-MM-dd}.txt", Filter = "Text|*.txt" };
        if (d.ShowDialog(this) != true) return;
        var sb = new StringBuilder();
        foreach (var t in _all)
            sb.AppendLine($"[{t.Start:hh\\:mm\\:ss}] {t.Lang.ToUpperInvariant()}: {t.Text}").AppendLine($"           {(t.Lang == "fr" ? "EN" : "FR")}: {t.Translation}").AppendLine();
        File.WriteAllText(d.FileName, sb.ToString(), Encoding.UTF8);
    }

    void ExportSrt_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.SaveFileDialog { FileName = $"Interpret+ transcript {DateTime.Now:yyyy-MM-dd}.srt", Filter = "Subtitles|*.srt" };
        if (d.ShowDialog(this) != true) return;
        var sb = new StringBuilder(); int n = 1;
        static string T(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
        foreach (var t in _all)
            sb.AppendLine((n++).ToString()).AppendLine($"{T(t.Start)} --> {T(t.End)}").AppendLine(t.Text).AppendLine(t.Translation).AppendLine();
        File.WriteAllText(d.FileName, sb.ToString(), Encoding.UTF8);
    }
}
