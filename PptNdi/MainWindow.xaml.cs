using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PptNdi.Capture;
using PptNdi.Ndi;
using PptNdi.Outputs;
using PptNdi.Ppt;
using PptNdi.Remote;

namespace PptNdi;

public partial class MainWindow : Window, IAppHost
{
    private sealed record Dev(string Id, string Name);

    // ---------------- IAppHost (web controller "App" tab) ----------------
    private long _appVersion;
    private volatile string _appJson = "{}";
    private volatile string _statusJson = "{}";
    public long AppVersion => Interlocked.Read(ref _appVersion);
    public string AppJson => _appJson;
    public string StatusJson => _statusJson;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = null };

    private void BuildAppJson()
    {
        var devs = ((List<Dev>)AudioDevice.ItemsSource).Select(d => new { id = d.Id, name = d.Name });
        _appJson = JsonSerializer.Serialize(new
        {
            t = "app",
            settings = _s,
            fonts = (List<string>)NotesFont.ItemsSource,
            devices = devs,
            fps = SlideFps.Items.Cast<string>(),
            resolutions = OutputRes.Items.Cast<string>(),
            voiceSources = _voiceSources.Select(d => new { id = d.Id, name = d.Name }),
        }, JsonOpts);
        Interlocked.Increment(ref _appVersion);
    }

    private static readonly HashSet<string> RestartKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SlideEnabled", "NextEnabled", "NotesEnabled", "PrompterEnabled", "PresenterEnabled", "SlideName", "NextName", "NotesName", "PrompterName", "PresenterName",
        "SlideFps", "StaticFps", "OutputWidth", "OutputHeight", "AudioEnabled", "AudioDeviceId", "RemotePort",
    };

    public void SetValues(JsonElement values, bool restart)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            SyncFromRemote();   // pull in live remote changes (text size, flips) first so they aren't overwritten
            bool styleChanged = false;
            foreach (var prop in values.EnumerateObject())
            {
                var pi = typeof(Settings).GetProperty(prop.Name);
                if (pi == null || !pi.CanWrite) continue;
                try
                {
                    object? v = pi.PropertyType == typeof(bool) ? prop.Value.GetBoolean()
                        : pi.PropertyType == typeof(int) ? (int)prop.Value.GetDouble()
                        : pi.PropertyType == typeof(double) ? prop.Value.GetDouble()
                        : prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.ToString();
                    pi.SetValue(_s, v);
                    if (!RestartKeys.Contains(prop.Name) && !prop.Name.StartsWith("Voice")) styleChanged = true;
                }
                catch { }
            }
            LoadUi();
            if (styleChanged) _engine?.Notes?.ApplyStyle(_s);
            if (values.EnumerateObject().Any(p => p.Name == "VoiceSource")) RefreshVoiceSources();
            _engine?.Voice?.Configure(_s);
            _clicker?.Apply(_s);
            _s.Save();
            if (restart) await RestartOutputs();
        });
    }

    private const string SampleNotes =
        "Welcome everyone, and thank you for being here tonight.\n\n" +
        "Start with the story about the first prototype — keep it under a minute.\n\n" +
        "• Highlight the three key results\n• Pause for applause after the reveal\n\n" +
        "Then hand over to the panel for questions.";

    private Settings _s = Settings.Load();
    private Engine? _engine;
    private PresenterEditor? _presenter;
    private Clicker? _clicker;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _applyTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private bool _closing, _loading;
    private string _previewText = "";
    private DateTime _copiedAt;

    private static readonly Brush LiveBrush = (Brush)Application.Current.Resources["Live"];
    private static readonly Brush IdleBrush = (Brush)Application.Current.Resources["Idle"];
    private static readonly Brush WarnBrush = (Brush)Application.Current.Resources["Warn"];
    private static readonly Brush AccentBrush = (Brush)Application.Current.Resources["Accent"];

    public MainWindow()
    {
        InitializeComponent();
        foreach (var f in new[] { "60", "59.94", "50", "30", "29.97", "25", "24" }) { SlideFps.Items.Add(f); StaticFps.Items.Add(f); }
        foreach (var r in new[] { "1280x720", "1920x1080", "2560x1440", "3840x2160" }) OutputRes.Items.Add(r);
        NotesFont.ItemsSource = Fonts.SystemFontFamilies
            .Where(f => NotesOutput.HasLetters(new Typeface(f, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal)))
            .Select(f => f.Source).Distinct().OrderBy(x => x).ToList();
        var devs = new List<Dev> { new("", "Default output device") };
        try { devs.AddRange(AudioSource.ListOutputDevices().Select(d => new Dev(d.id, d.name))); } catch { }
        AudioDevice.ItemsSource = devs;

        _presenter = new PresenterEditor(_s);
        _presenter.Changed += () => { _s.Save(); _engine?.Presenter?.SetLayout(_s.Clone()); };
        PresenterHost.Content = _presenter;
        RefreshVoiceSources();
        LoadUi();
        ShowDeckConfig();
        _timer.Tick += (_, _) => RefreshStatus();
        _applyTimer.Tick += (_, _) => { _applyTimer.Stop(); _engine?.Notes?.ApplyStyle(_s); _s.Save(); };
        SourceInitialized += (_, _) => { UseDarkTitleBar(); _clicker = new Clicker(() => _engine?.Monitor); _clicker.Apply(_s); };
        Loaded += async (_, _) => await StartEngine();
        Closing += OnClosing;
    }

    // ---------------- remote open/close: folder and key (this PC only) ----------------
    private void ShowDeckConfig()
    {
        var d = DeckConfig.Current;
        DeckFolder.Text = d.Folder.Length > 0 ? d.Folder : "No show folder set: decks can't be opened remotely.";
        DeckFolderClear.IsEnabled = d.Folder.Length > 0;
        DeckKeyState.Text = d.NeedsKey ? "Key is on: opening and closing needs it." : "No key: anyone on this network can open and close decks.";
        DeckKeyRemove.IsEnabled = d.NeedsKey;
        DeckTree.Children.Clear();
        string[] last = [];
        foreach (var f in d.Files())
        {
            var parts = f.Dir.Length == 0 ? [] : f.Dir.Split('/');
            int i = 0; while (i < parts.Length && i < last.Length && parts[i] == last[i]) i++;
            for (; i < parts.Length; i++)
                DeckTree.Children.Add(new System.Windows.Controls.TextBlock { Text = "▸ " + parts[i], FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Dim"), Margin = new Thickness(i * 18, 6, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis });
            last = parts;
            DeckTree.Children.Add(new System.Windows.Controls.TextBlock { Text = f.Name, ToolTip = f.Name, Margin = new Thickness(parts.Length * 18, 1, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis });
        }
        if (d.Folder.Length > 0 && DeckTree.Children.Count == 0)
            DeckTree.Children.Add(new System.Windows.Controls.TextBlock { Text = "No PowerPoint files in this folder.", Foreground = (Brush)FindResource("Dim") });
    }
    private void DeckRefresh_Click(object sender, RoutedEventArgs e) => ShowDeckConfig();

    private void SaveDeckConfig()
    {
        try { DeckConfig.Current.Save(); }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't save:\n" + ex.Message, "PPT+", MessageBoxButton.OK, MessageBoxImage.Warning); }
        ShowDeckConfig();
    }

    private void DeckFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Folder with the decks for this show" };
        if (Directory.Exists(DeckConfig.Current.Folder)) dlg.InitialDirectory = DeckConfig.Current.Folder;
        if (dlg.ShowDialog(this) != true) return;
        DeckConfig.Current.Folder = dlg.FolderName;
        SaveDeckConfig();
    }
    private void DeckFolderClear_Click(object sender, RoutedEventArgs e) { DeckConfig.Current.Folder = ""; SaveDeckConfig(); }
    private void DeckKeySet_Click(object sender, RoutedEventArgs e)
    {
        if (DeckKey.Password.Length == 0) return;
        DeckConfig.Current.SetKey(DeckKey.Password); DeckKey.Clear(); SaveDeckConfig();
    }
    private void DeckKeyRemove_Click(object sender, RoutedEventArgs e) { DeckConfig.Current.SetKey(""); SaveDeckConfig(); }

    // ---------------- settings <-> UI ----------------
    private void LoadUi()
    {
        _loading = true;
        SlideEnabled.IsChecked = _s.SlideEnabled; NextEnabled.IsChecked = _s.NextEnabled;
        NotesEnabled.IsChecked = _s.NotesEnabled; PrompterEnabled.IsChecked = _s.PrompterEnabled;
        PresenterEnabled.IsChecked = _s.PresenterEnabled; PresenterName.Text = _s.PresenterName;
        _presenter?.Load(_s);
        SlideName.Text = _s.SlideName; NextName.Text = _s.NextName; NotesName.Text = _s.NotesName; PrompterName.Text = _s.PrompterName;
        SlideFps.SelectedItem = _s.SlideFps; StaticFps.SelectedItem = _s.StaticFps;
        OutputRes.SelectedItem = $"{_s.OutputWidth}x{_s.OutputHeight}";
        AudioEnabled.IsChecked = _s.AudioEnabled;
        var devs = (List<Dev>)AudioDevice.ItemsSource;
        AudioDevice.SelectedItem = devs.FirstOrDefault(d => d.Id == _s.AudioDeviceId) ?? devs[0];
        RemotePort.Text = _s.RemotePort.ToString();
        ClickerEnabled.IsChecked = _s.ClickerEnabled; ClickerNext.Text = _s.ClickerNext; ClickerBack.Text = _s.ClickerBack;
        ClickerVmix.IsChecked = _s.ClickerVmix; ClickerVmixHost.Text = _s.ClickerVmixHost; ClickerVmixInput.Text = _s.ClickerVmixInput.ToString();

        var fonts = (List<string>)NotesFont.ItemsSource;
        if (!fonts.Contains(_s.NotesFont)) _s.NotesFont = fonts.Contains("Segoe UI") ? "Segoe UI" : fonts.FirstOrDefault() ?? "Segoe UI";
        NotesFont.SelectedItem = _s.NotesFont;
        NotesFontSize.Value = _s.NotesFontSize;
        NotesLineSpacing.Value = _s.NotesLineSpacing;
        NotesMargin.Value = _s.NotesMargin;
        NotesTextColor.Hex = _s.NotesTextColor; NotesBackColor.Hex = _s.NotesBackColor;
        NotesHeader.IsChecked = _s.NotesHeader; NotesScrollbar.IsChecked = _s.NotesScrollbar; NotesResetOnSlide.IsChecked = _s.NotesResetOnSlide;

        TpFlipH.IsChecked = _s.PrompterFlipH; TpFlipV.IsChecked = _s.PrompterFlipV;
        TpMargin.Maximum = _s.OutputWidth * 0.4;
        TpMargin.Value = _s.PrompterSideMargin;
        TpTextColor.Hex = _s.PrompterTextColor; TpBackColor.Hex = _s.PrompterBackColor;
        VoiceEnabled.IsChecked = _s.VoiceFollowEnabled;
        VoiceSens.Value = _s.VoiceSensitivity; VoiceSpeed.Value = _s.VoiceSpeedScale;
        VoiceMatch.Value = _s.VoiceMatchThreshold;
        VoiceMode.SelectedIndex = _s.VoiceFollowMode == "pace" ? 1 : 0;
        SelectVoiceSource(_s.VoiceSource);
        _loading = false;
        UpdateValueLabels();
        UpdatePreviews();
        BuildAppJson();
    }

    private void ReadStyle()
    {
        _s.NotesFont = NotesFont.SelectedItem as string ?? "Segoe UI";
        _s.NotesFontSize = Math.Round(NotesFontSize.Value);
        _s.NotesLineSpacing = Math.Round(NotesLineSpacing.Value, 2);
        _s.NotesMargin = Math.Round(NotesMargin.Value);
        _s.NotesTextColor = NotesTextColor.Hex; _s.NotesBackColor = NotesBackColor.Hex;
        _s.NotesHeader = NotesHeader.IsChecked == true; _s.NotesScrollbar = NotesScrollbar.IsChecked == true;
        _s.NotesResetOnSlide = NotesResetOnSlide.IsChecked == true;
        _s.PrompterFlipH = TpFlipH.IsChecked == true; _s.PrompterFlipV = TpFlipV.IsChecked == true;
        _s.PrompterSideMargin = Math.Round(TpMargin.Value);
        _s.PrompterTextColor = TpTextColor.Hex; _s.PrompterBackColor = TpBackColor.Hex;
    }

    private void ReadOutputs()
    {
        _s.SlideEnabled = SlideEnabled.IsChecked == true; _s.NextEnabled = NextEnabled.IsChecked == true;
        _s.NotesEnabled = NotesEnabled.IsChecked == true; _s.PrompterEnabled = PrompterEnabled.IsChecked == true;
        _s.SlideName = Clean(SlideName.Text, "PPT Slide"); _s.NextName = Clean(NextName.Text, "PPT Next");
        _s.NotesName = Clean(NotesName.Text, "PPT Notes"); _s.PrompterName = Clean(PrompterName.Text, "PPT Teleprompter");
        _s.PresenterEnabled = PresenterEnabled.IsChecked == true; _s.PresenterName = Clean(PresenterName.Text, "PPT Presenter");
        _s.SlideFps = SlideFps.SelectedItem as string ?? "30"; _s.StaticFps = StaticFps.SelectedItem as string ?? "30";
        var res = (OutputRes.SelectedItem as string ?? "1920x1080").Split('x');
        _s.OutputWidth = int.Parse(res[0]); _s.OutputHeight = int.Parse(res[1]);
        _s.AudioEnabled = AudioEnabled.IsChecked == true;
        _s.AudioDeviceId = (AudioDevice.SelectedItem as Dev)?.Id ?? "";
        if (int.TryParse(RemotePort.Text, out var port) && port is > 0 and < 65536) _s.RemotePort = port;
        static string Clean(string t, string fb) => string.IsNullOrWhiteSpace(t) ? fb : t.Trim();
    }

    private void Style_Changed(object sender, EventArgs e)
    {
        if (_loading || !IsLoaded) return;
        ReadStyle();
        UpdateValueLabels();
        UpdatePreviews();
        _applyTimer.Stop(); _applyTimer.Start();
        BuildAppJson();
    }

    private void Prompter_Changed(object sender, EventArgs e)
    {
        if (_loading || !IsLoaded) return;
        ReadStyle();
        UpdateValueLabels();
        UpdatePreviews();
        _engine?.Notes?.SetPrompter(_s.PrompterFlipH, _s.PrompterFlipV, _s.PrompterSideMargin);
        _applyTimer.Stop(); _applyTimer.Start();
        BuildAppJson();
    }

    // ---------------- clicker ----------------
    private void Clicker_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        _s.ClickerEnabled = ClickerEnabled.IsChecked == true;
        _s.ClickerVmix = ClickerVmix.IsChecked == true;
        _s.ClickerVmixHost = ClickerVmixHost.Text.Trim();
        if (int.TryParse(ClickerVmixInput.Text, out var n) && n > 0) _s.ClickerVmixInput = n;
        ClickerVmixInput.Text = _s.ClickerVmixInput.ToString();
        _clicker?.Apply(_s);
        _s.Save();
    }

    // while a key box has focus the hotkeys are released, so pressing the clicker types its key into the box
    private void ClickerKey_Focus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => _clicker?.Pause(true);
    private void ClickerKey_Blur(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) { _clicker?.Apply(_s); _clicker?.Pause(false); }
    private void ClickerKey_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Tab) return;
        e.Handled = true;
        if (Clicker.Format(e) is not { } k) return;
        var box = (System.Windows.Controls.TextBox)sender;
        box.Text = k;
        if (box == ClickerNext) _s.ClickerNext = k; else _s.ClickerBack = k;
        _s.Save(); _clicker?.Apply(_s);
    }

    // ---------------- voice follow ----------------
    private List<Dev> _voiceSources = new() { new("", "None") };
    private DateTime _lastVoiceScan;
    private string _voiceIds = "";

    private void RefreshVoiceSources()
    {
        var keep = _s.VoiceSource;
        _voiceSources = PptNdi.Capture.VoiceFollow.ListSources().Select(x => new Dev(x.id, x.name)).ToList();
        bool was = _loading; _loading = true;
        VoiceSource.ItemsSource = _voiceSources;
        SelectVoiceSource(keep);
        _loading = was;
    }

    private void SelectVoiceSource(string id)
    {
        var hit = _voiceSources.FirstOrDefault(d => d.Id == id);
        if (hit == null && !string.IsNullOrEmpty(id))
        {   // keep a remembered source selectable even while it is offline
            hit = new Dev(id, PptNdi.Capture.VoiceFollow.Label(id) + " (offline)");
            _voiceSources.Add(hit);
            VoiceSource.ItemsSource = null; VoiceSource.ItemsSource = _voiceSources;
        }
        VoiceSource.SelectedItem = hit ?? _voiceSources[0];
    }

    private void Voice_Changed(object sender, EventArgs e)
    {
        if (_loading || !IsLoaded) return;
        _s.VoiceFollowEnabled = VoiceEnabled.IsChecked == true;
        _s.VoiceSource = (VoiceSource.SelectedItem as Dev)?.Id ?? "";
        _s.VoiceSensitivity = Math.Round(VoiceSens.Value);
        _s.VoiceSpeedScale = Math.Round(VoiceSpeed.Value, 2);
        _s.VoiceMatchThreshold = Math.Round(VoiceMatch.Value);
        _s.VoiceFollowMode = (VoiceMode.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "words";
        UpdateValueLabels();
        _engine?.Voice?.Configure(_s);
        _s.Save();
        BuildAppJson();
    }

    private void VoiceRefresh_Click(object sender, RoutedEventArgs e) { RefreshVoiceSources(); BuildAppJson(); }
    private void VoiceSource_Opened(object? sender, EventArgs e) => RefreshVoiceSources();

    private void UpdateValueLabels()
    {
        FontSizeVal.Text = $"{NotesFontSize.Value:0}px";
        VoiceSensVal.Text = $"{VoiceSens.Value:0} dB";
        VoiceSpeedVal.Text = $"{VoiceSpeed.Value:0.00}x";
        VoiceMatchVal.Text = $"{VoiceMatch.Value:0}%";
        bool pace = VoiceMode.SelectedIndex == 1;
        VoiceSpeedRow.IsEnabled = pace; VoiceSpeedLabel.Opacity = pace ? 1 : 0.45;
        VoiceMatch.IsEnabled = !pace;
        LineSpacingVal.Text = $"{NotesLineSpacing.Value:0.00}×";
        MarginVal.Text = $"{NotesMargin.Value:0}px";
        TpMarginVal.Text = $"{TpMargin.Value:0}px";
    }

    // ---------------- previews (WYSIWYG at 1920x1080, scaled by a Viewbox) ----------------
    private static Brush BrushOf(string hex, Color fb)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); } catch { return new SolidColorBrush(fb); }
    }

    private void UpdatePreviews()
    {
        double sx = 1920.0 / Math.Max(1, _s.OutputWidth); // previews are drawn on a 1920 canvas
        var text = string.IsNullOrWhiteSpace(_previewText) ? SampleNotes : _previewText;
        var font = new FontFamily(_s.NotesFont);
        double fs = _s.NotesFontSize * sx;

        var fg = BrushOf(_s.NotesTextColor, Colors.White);
        NotesPrevRoot.Background = BrushOf(_s.NotesBackColor, Colors.Black);
        double m = _s.NotesMargin * sx;
        NotesPrevPanel.Margin = new Thickness(m, m * 0.5, m + (_s.NotesScrollbar ? 20 : 0), m * 0.5);
        NotesPrevHeader.Visibility = _s.NotesHeader ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in new[] { NotesPrevHdrL, NotesPrevHdrR }) { t.Foreground = fg; t.FontFamily = font; }
        NotesPrevHdrLine.Background = fg;
        NotesPrevHdrR.Text = DateTime.Now.ToString("h:mm:ss tt");
        NotesPrevText.Text = text;
        NotesPrevText.Foreground = fg; NotesPrevText.FontFamily = font; NotesPrevText.FontSize = fs;
        NotesPrevText.LineHeight = fs * _s.NotesLineSpacing;
        NotesPrevText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

        TpPrevRoot.Background = BrushOf(_s.PrompterBackColor, Colors.Black);
        TpPrevText.Text = text;
        TpPrevText.Foreground = BrushOf(_s.PrompterTextColor, Colors.White);
        TpPrevText.FontFamily = font; TpPrevText.FontSize = fs;
        TpPrevText.LineHeight = fs * _s.NotesLineSpacing;
        TpPrevText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        double pm = _s.PrompterSideMargin * sx;
        TpPrevText.Margin = new Thickness(pm, m * 0.5, pm, m * 0.5);
        TpPrevFlip.ScaleX = _s.PrompterFlipH ? -1 : 1;
        TpPrevFlip.ScaleY = _s.PrompterFlipV ? -1 : 1;
    }

    // ---------------- engine ----------------
    private async Task StartEngine()
    {
        if (!NdiLib.Initialize(out var err))
        {
            ShowErrors(new[] { err });
            MessageBox.Show(err, "NDI", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        _engine = new Engine(_s, this);
        _engine.Monitor.NotesChanged += OnNotesChanged;
        await _engine.StartRemoteAsync();
        var prev = RemoteIp.SelectedItem as string;
        var ips = RemoteServer.LocalIps();
        RemoteIp.ItemsSource = ips;
        RemoteIp.SelectedItem = prev != null && ips.Contains(prev) ? prev : ips[0];
        UpdateRemoteLink();
        _timer.Start();
    }

    private void OnNotesChanged(NotesDoc doc, int idx, int count, bool changed)
    {
        var text = string.Join("\n", doc.Paragraphs.Select(p =>
            (p.Bullet != null ? p.Bullet + "  " : "") + string.Concat(p.Runs.Select(r => r.Text)).Replace('\v', '\n')));
        Dispatcher.BeginInvoke(() =>
        {
            _previewText = text.Length > 1500 ? text[..1500] : text;
            NotesPrevHdrL.Text = count > 0 ? $"Slide {idx} / {count}" : "No slide";
            UpdatePreviews();
        });
    }

    private async Task StopEngine()
    {
        _timer.Stop();
        if (_engine != null)
        {
            _engine.Monitor.NotesChanged -= OnNotesChanged;
            SyncFromRemote();
            await _engine.DisposeAsync();
            _engine = null;
        }
    }

    /// <summary>Pull in changes made from the web remote (text size, prompter flips/margin).</summary>
    private void SyncFromRemote()
    {
        var cs = _engine?.Notes?.CurrentStyle;
        if (cs == null) return;
        bool changed = false;
        _loading = true;
        if (Math.Abs(cs.NotesFontSize - _s.NotesFontSize) > 0.5 && !NotesFontSize.IsMouseCaptureWithin)
        { _s.NotesFontSize = cs.NotesFontSize; NotesFontSize.Value = cs.NotesFontSize; changed = true; }
        if (cs.PrompterFlipH != _s.PrompterFlipH) { _s.PrompterFlipH = cs.PrompterFlipH; TpFlipH.IsChecked = cs.PrompterFlipH; changed = true; }
        if (cs.PrompterFlipV != _s.PrompterFlipV) { _s.PrompterFlipV = cs.PrompterFlipV; TpFlipV.IsChecked = cs.PrompterFlipV; changed = true; }
        if (Math.Abs(cs.PrompterSideMargin - _s.PrompterSideMargin) > 0.5 && !TpMargin.IsMouseCaptureWithin)
        { _s.PrompterSideMargin = cs.PrompterSideMargin; TpMargin.Value = cs.PrompterSideMargin; changed = true; }
        _loading = false;
        if (changed) { UpdateValueLabels(); UpdatePreviews(); _s.Save(); BuildAppJson(); }
    }

    private static string Rx(int n) => n == 1 ? "1 receiver" : $"{n} receivers";

    private readonly List<object> _cards = new();

    private void SetCard(System.Windows.Shapes.Ellipse dot, System.Windows.Controls.TextBlock title, System.Windows.Controls.TextBlock detail,
        System.Windows.Controls.TextBlock rx, bool enabled, string name, string text, int receivers, bool active)
    {
        title.Text = name;
        detail.Text = enabled ? text : "Disabled — turn on in Outputs & audio";
        rx.Text = enabled ? Rx(receivers) : "off";
        dot.Fill = !enabled ? IdleBrush : receivers > 0 ? LiveBrush : active ? AccentBrush : WarnBrush;
        title.Opacity = enabled ? 1 : 0.5;
        _cards.Add(new { name, enabled, detail = detail.Text, receivers, state = !enabled ? "off" : receivers > 0 ? "live" : active ? "ready" : "waiting" });
    }

    private void RefreshStatus()
    {
        var e = _engine;
        if (_clicker != null) ClickerState.Text = _clicker.Status;
        if (e == null) return;
        SyncFromRemote();

        _cards.Clear();
        var snap = e.Monitor.Snapshot;
        PptStatus.Text = !snap.Running ? "PowerPoint not running"
            : snap.InShow ? (snap.ShowEnded ? "Slide show, end screen" : $"Slide show, {snap.SlideIndex} / {snap.SlideCount}")
            : snap.SlideCount > 0 ? $"Editing, slide {snap.SlideIndex} / {snap.SlideCount}"
            : "No presentation open";
        PptDot.Fill = !snap.Running ? IdleBrush : snap.InShow ? LiveBrush : WarnBrush;

        var so = e.Slide;
        so?.UpdateStats();
        SetCard(SlideDot, SlideTitle, SlideDetail, SlideRx, so != null, e.Settings.SlideName,
            so == null ? "" : snap.InShow
                ? $"{so.CaptureInfo}, NDI {e.Settings.SlideFps} fps, screen changes {so.CaptureFps:0}/s\nAudio: {so.AudioInfo}"
                : $"Waiting for slide show (sending black)\nAudio: {so.AudioInfo}",
            so?.Connections ?? 0, snap.InShow);
        AudioMeter.Value = so == null ? 0 : Math.Min(1, so.AudioPeak);

        var n = e.Next;
        SetCard(NextDot, NextTitle, NextDetail, NextRx, n != null, e.Settings.NextName, n?.Info ?? "", n?.Connections ?? 0, snap.Running);

        var no = e.Notes;
        var st = no?.Status;
        string pos = st == null ? "" : st.MaxScroll > 0 ? $"{100 * st.Scroll / st.MaxScroll:0}% scrolled" : "fits on screen";
        string notesTxt = st == null ? "" : !st.HasNotes ? "No notes on this slide" : $"{st.FontSize:0}px, {pos}" + (st.AutoPlaying ? $", auto {st.AutoSpeed:0} px/s" : "");
        SetCard(NotesDot, NotesTitle, NotesDetail, NotesRx, no?.HasNotesFeed == true, e.Settings.NotesName, notesTxt, no?.NotesConnections ?? 0, snap.Running);
        string tpTxt = st == null ? "" : $"{notesTxt}\n" + (st.FlipH || st.FlipV ? $"Flipped {(st.FlipH ? "H" : "")}{(st.FlipV ? "V" : "")}" : "Not flipped") + $", side margin {st.PrompterMargin:0}px";
        SetCard(TpDot, TpTitle, TpDetail, TpRx, no?.HasPrompterFeed == true, e.Settings.PrompterName, tpTxt, no?.PrompterConnections ?? 0, snap.Running);

        // keep the voice source list fresh (NDI sources come and go)
        if ((DateTime.Now - _lastVoiceScan).TotalSeconds > 4 && !VoiceSource.IsDropDownOpen)
        {
            _lastVoiceScan = DateTime.Now;
            var ids = string.Join("|", PptNdi.Capture.VoiceFollow.ListSources().Select(x => x.id));
            if (ids != _voiceIds) { _voiceIds = ids; RefreshVoiceSources(); BuildAppJson(); }
        }
        var vf = e.Voice;
        VoiceStatus.Text = vf == null ? "Needs the Notes or Teleprompter output" : (_s.VoiceFollowEnabled ? "" : "Off - ") + vf.Status;
        VoiceDot.Fill = vf == null || !vf.HasAudio ? IdleBrush : vf.Speaking ? LiveBrush : WarnBrush;
        VoiceMeter.Value = vf == null ? 0 : Math.Clamp((vf.LevelDb + 60) / 60, 0, 1);

        if ((DateTime.Now - _copiedAt).TotalSeconds > 3)
            RemoteClients.Text = e.Remote != null ? (e.Remote.ClientCount == 1 ? "1 device connected" : $"{e.Remote.ClientCount} devices connected") : "Remote is off (enable Notes or Teleprompter)";

        if (_s.NotesHeader && DateTime.Now.Millisecond < 100) NotesPrevHdrR.Text = DateTime.Now.ToString("h:mm:ss tt");

        var errs = e.Errors.Concat(new[] { so?.LastError, e.Monitor.LastError is { } me ? "PowerPoint: " + me : null }).Where(x => !string.IsNullOrEmpty(x)).ToList();
        ShowErrors(errs);
        _statusJson = JsonSerializer.Serialize(new
        {
            t = "appStatus",
            ppt = new { text = PptStatus.Text, state = !snap.Running ? "off" : snap.InShow ? "live" : "edit" },
            outputs = _cards.ToArray(),
            kinds = new[] { "Current slide, video + audio", "Next slide", "Notes", "Teleprompter" },
            audioPeak = Math.Round(so?.AudioPeak ?? 0, 3),
            remoteClients = e.Remote?.ClientCount ?? 0,
            voice = new { on = _s.VoiceFollowEnabled, status = VoiceStatus.Text, speaking = vf?.Speaking ?? false, wpm = Math.Round(vf?.Wpm ?? 0), level = Math.Round(vf?.LevelDb ?? -90, 1), hasAudio = vf?.HasAudio ?? false },
            errors = errs,
        });
    }

    private void ShowErrors(IEnumerable<string?> errs)
    {
        var list = errs.Where(x => !string.IsNullOrEmpty(x)).ToList();
        ErrorText.Text = string.Join("\n", list);
        ErrorCard.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- remote link ----------------
    private string RemoteLink => $"http://{RemoteIp.SelectedItem as string ?? "localhost"}:{_s.RemotePort}/";

    private void UpdateRemoteLink()
    {
        bool on = _engine?.Remote != null;
        RemoteUrl.Text = on ? RemoteLink : "Remote is off";
        QrImage.Source = null;
        if (!on) return;
        using var gen = new QRCoder.QRCodeGenerator();
        using var data = gen.CreateQrCode(RemoteLink, QRCoder.QRCodeGenerator.ECCLevel.M);
        var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
        var bmp = new BitmapImage();
        bmp.BeginInit(); bmp.StreamSource = new MemoryStream(png); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.EndInit();
        QrImage.Source = bmp;
    }

    private void RemoteIp_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateRemoteLink();

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (_engine?.Remote == null) return;
        try { Clipboard.SetText(RemoteLink); _copiedAt = DateTime.Now; RemoteClients.Text = "✓ Link copied — paste it into a browser on the other device."; } catch { }
    }

    private void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (_engine?.Remote == null) return;
        Process.Start(new ProcessStartInfo(RemoteLink) { UseShellExecute = true });
    }

    // ---------------- buttons ----------------
    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        ReadOutputs();
        ReadStyle();
        await RestartOutputs();
    }

    private bool _restarting;
    private async Task RestartOutputs()
    {
        if (_restarting) return;
        _restarting = true;
        ApplyBtn.IsEnabled = false;
        try
        {
            await StopEngine();
            _s.Save();
            TpMargin.Maximum = _s.OutputWidth * 0.4;
            await StartEngine();
            BuildAppJson();
        }
        finally { ApplyBtn.IsEnabled = true; _restarting = false; }
    }

    private void PageUp_Click(object sender, RoutedEventArgs e) => _engine?.Notes?.Page(-1);
    private void PageDown_Click(object sender, RoutedEventArgs e) => _engine?.Notes?.Page(1);
    private void Top_Click(object sender, RoutedEventArgs e) => _engine?.Notes?.Top();
    private void PrevSlide_Click(object sender, RoutedEventArgs e) => _engine?.Monitor.RequestSlideMove(-1);
    private void NextSlide_Click(object sender, RoutedEventArgs e) => _engine?.Monitor.RequestSlideMove(1);

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        _clicker?.Dispose();
        SyncFromRemote();
        ReadStyle();
        _s.Save();
        await StopEngine();
        Application.Current.Shutdown();
    }

    // ---------------- dark title bar ----------------
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private void UseDarkTitleBar()
    {
        var h = new WindowInteropHelper(this).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
        int caption = 0x00110E0E; // COLORREF (BGR) for #0E0E11
        DwmSetWindowAttribute(h, 35, ref caption, 4);
    }
}
