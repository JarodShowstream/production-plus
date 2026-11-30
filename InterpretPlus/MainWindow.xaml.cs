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
    readonly Helper _helper;
    CancellationTokenSource? _signIn;

    public MainWindow()
    {
        InitializeComponent();
        _helper = new Helper(_s.HelperUrl);
        _helper.Changed += () => Dispatcher.BeginInvoke(ShowSignIn);
        HelperBox.Text = _helper.BaseUrl;
        FillRecent(); PresetBox.Text = _s.LastPreset;
        Loaded += async (_, _) =>
        {
            ShowSetup();
            ShowSignIn();
            try { if (await _helper.Restore()) MeetingStatus.Text = "Signed in from last time."; }
            catch (Exception ex) { SignInText.Text = ex.Message; }
            ShowSignIn();
        };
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

    // ---------- local engine install ----------

    CancellationTokenSource? _setup;

    string PackDir => string.IsNullOrEmpty(_s.PackDir) ? LocalEngine.DefaultPack() : _s.PackDir;

    void ShowSetup()
    {
        bool ready = LocalEngine.PackReady(PackDir);
        SetupPanel.Visibility = ready && _setup == null ? Visibility.Collapsed : Visibility.Visible;
        StartBtn.IsEnabled = ready || _s.Engine == "cloud";
    }

    async void Setup_Click(object sender, RoutedEventArgs e)
    {
        if (_setup != null)
        {
            if (MessageBox.Show(this, "Stop installing the local engine? You can start again later; finished parts are kept.", "Interpret+", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                _setup.Cancel();
            return;
        }
        _setup = new CancellationTokenSource();
        SetupBtn.Content = "Cancel"; SetupBtn.Style = (Style)FindResource(typeof(Button));
        SetupBar.Visibility = Visibility.Visible; SetupBar.Value = 0;
        SetupText.Text = "Starting…";
        try
        {
            await EngineSetup.Install(LocalEngine.InstalledPack, step => Dispatcher.BeginInvoke(() =>
            {
                SetupText.Text = step;
                if (int.TryParse(step.Split('/')[0], out var n)) SetupBar.Value = n - 1;
            }), _setup.Token);
            _s.PackDir = ""; _s.Save();
            SetupText.Text = "Local engine installed.";
        }
        catch (OperationCanceledException) { SetupText.Text = "Install stopped. Click Install local engine to carry on."; }
        catch (Exception ex) { SetupText.Text = "Install failed: " + ex.Message; }
        finally
        {
            _setup.Dispose(); _setup = null;
            SetupBtn.Content = "Install local engine"; SetupBtn.Style = (Style)FindResource("AccentButton");
            SetupBar.Visibility = Visibility.Collapsed;
            ShowSetup();
        }
    }

    // ---------- Zoom sign-in ----------

    void ShowSignIn()
    {
        bool busy = _signIn != null;
        SignInBtn.Content = busy ? "Cancel" : _helper.SignedIn ? "Sign out" : "Sign in with Zoom";
        if (_helper.SignedIn) SignInText.Text = "Signed in as " + _helper.Email;
        else if (busy) SignInText.Text = "Finish signing in in your browser…";
        else if (SignInText.Text.StartsWith("Signed in") || SignInText.Text.StartsWith("Finish")) SignInText.Text = "Not signed in";
        SignInLight.Fill = (Brush)FindResource(_helper.SignedIn ? "Live" : busy ? "Warn" : "Idle");
        CheckJoinBtn.IsEnabled = _helper.SignedIn;
    }

    async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_signIn != null) { _signIn.Cancel(); return; }
        if (_helper.SignedIn)
        {
            if (MessageBox.Show(this, $"Sign out {_helper.Email} on this computer?", "Interpret+", MessageBoxButton.OKCancel) == MessageBoxResult.OK) _helper.SignOut();
            return;
        }
        _signIn = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        ShowSignIn();
        try { await _helper.SignIn(_signIn.Token); }
        catch (OperationCanceledException) { SignInText.Text = "Sign-in cancelled"; }
        catch (Exception ex) { SignInText.Text = ex.Message; }
        finally { _signIn.Dispose(); _signIn = null; ShowSignIn(); Activate(); }
    }

    void Helper_Changed(object sender, RoutedEventArgs e)
    {
        var url = HelperBox.Text.Trim().TrimEnd('/');
        if (url.Length == 0) url = Helper.DefaultUrl;
        if (url == _helper.BaseUrl) return;
        _helper.BaseUrl = _s.HelperUrl = HelperBox.Text = url; _s.Save();
        _helper.SignOut();
        SignInText.Text = "Helper changed. Sign in again.";
    }

    // ---------- meetings ----------

    static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());

    void FillRecent()
    {
        MeetingBox.Items.Clear();
        foreach (var m in _s.RecentMeetings.OrderByDescending(m => m.Used)) MeetingBox.Items.Add(m);
    }

    void Meeting_Picked(object sender, SelectionChangedEventArgs e)
    {
        if (MeetingBox.SelectedItem is RecentMeeting m) { MeetingName.Text = m.Name; Dispatcher.BeginInvoke(() => MeetingBox.Text = RecentMeeting.Fmt(m.Number)); }
    }

    string CurrentMeeting() => MeetingBox.SelectedItem is RecentMeeting m && MeetingBox.Text == m.ToString() ? m.Number : Digits(MeetingBox.Text);

    void Remember(string number, string name)
    {
        _s.RecentMeetings.RemoveAll(x => x.Number == number);
        _s.RecentMeetings.Insert(0, new RecentMeeting { Number = number, Name = name.Trim(), Used = DateTime.Now });
        if (_s.RecentMeetings.Count > 12) _s.RecentMeetings.RemoveRange(12, _s.RecentMeetings.Count - 12);
        _s.Save(); FillRecent(); MeetingBox.Text = RecentMeeting.Fmt(number);
    }

    async void CheckJoin_Click(object sender, RoutedEventArgs e)
    {
        var mn = CurrentMeeting();
        if (mn.Length < 9) { MeetingStatus.Text = "Type the Zoom meeting number (9 to 11 digits)."; return; }
        Remember(mn, MeetingName.Text);
        CheckJoinBtn.IsEnabled = false; MeetingStatus.Text = "Checking…";
        try
        {
            var j = await _helper.JoinPass(mn);
            var obf = (string?)j["obf_token"]; var err = (string?)j["obf_error"];
            MeetingStatus.Text = obf != null
                ? "Ready: join pass and on-behalf token OK for " + RecentMeeting.Fmt(mn) + "."
                : "Join pass OK, but Zoom gave no on-behalf token: " + err + ". You need to be in the meeting (or it must be started) for meetings on other accounts.";
        }
        catch (Exception ex) { MeetingStatus.Text = ex.Message; }
        finally { CheckJoinBtn.IsEnabled = _helper.SignedIn; }
    }

    // ---------- show presets ----------

    async void PresetBox_Opened(object? sender, EventArgs e)
    {
        if (!_helper.SignedIn) { StatusText.Text = "Sign in with Zoom to use show presets."; return; }
        var typed = PresetBox.Text;
        try
        {
            var list = await _helper.Presets();
            PresetBox.Items.Clear();
            foreach (var p in list) PresetBox.Items.Add(new ComboBoxItem { Content = p.Name, ToolTip = $"Saved {p.Updated:yyyy-MM-dd HH:mm} by {p.By}" });
            PresetBox.Text = typed;
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    string PresetName() => (PresetBox.SelectedItem as ComboBoxItem)?.Content as string is { } n && PresetBox.Text == n ? n : PresetBox.Text.Trim();

    async void PresetLoad_Click(object sender, RoutedEventArgs e)
    {
        var name = PresetName();
        if (name.Length == 0) { StatusText.Text = "Pick a preset first."; return; }
        try
        {
            var p = await _helper.LoadPreset(name);
            GlossaryBox.Text = p.Glossary; LookSlider.Value = p.LookaheadSec; _s.DuckUnderVoice = p.DuckUnderVoice;
            if (p.MeetingNumber.Length > 0) { MeetingBox.Text = RecentMeeting.Fmt(p.MeetingNumber); MeetingName.Text = name; }
            _s.LastPreset = name; _s.Save();
            StatusText.Text = $"Loaded preset \"{name}\".";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    async void PresetSave_Click(object sender, RoutedEventArgs e)
    {
        var name = PresetName();
        if (name.Length == 0) { StatusText.Text = "Type a name for the preset (e.g. the client), then Save."; return; }
        var p = new ShowPreset { Glossary = GlossaryBox.Text, LookaheadSec = Math.Round(LookSlider.Value, 1), DuckUnderVoice = _s.DuckUnderVoice, MeetingNumber = CurrentMeeting() };
        try { await _helper.SavePreset(name, p); _s.LastPreset = name; _s.Save(); StatusText.Text = $"Saved preset \"{name}\" for every laptop."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    async void PresetDelete_Click(object sender, RoutedEventArgs e)
    {
        var name = PresetName();
        if (name.Length == 0) return;
        if (MessageBox.Show(this, $"Delete the preset \"{name}\" for every laptop?", "Interpret+", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        try { await _helper.DeletePreset(name); PresetBox.Text = ""; StatusText.Text = $"Deleted preset \"{name}\"."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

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
