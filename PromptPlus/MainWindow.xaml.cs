using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PptNdi.Outputs;
using PptNdi.Ppt;
using PptNdi.Remote;
using PptNdi.Script;

namespace PptNdi;

public partial class MainWindow : Window, IAppHost
{
    private readonly Settings _s = Settings.Load();
    private Engine? _engine;
    private bool _loading = true, _modified, _restarting, _inited;
    private string? _path;
    private NotesDoc _doc = NotesDoc.Empty;
    private readonly DispatcherTimer _scriptTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _autosave = new() { Interval = TimeSpan.FromSeconds(15) };
    private int _lastFollowPara = -1;
    private DateTime _lastVoiceScan;
    private static string AutosavePath => Path.Combine(Settings.Dir, "autosave.rtf");

    private sealed record Dev(string Id, string Name);
    private List<Dev> _voiceSources = new() { new("", "None") };

    // ---- IAppHost (web remote "App" tab)
    private long _appVersion;
    private string _appJson = "{}", _statusJson = "{}";
    public long AppVersion => Interlocked.Read(ref _appVersion);
    public string AppJson => _appJson;
    public string StatusJson => _statusJson;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = null };
    private List<string> _fonts = new();

    public MainWindow()
    {
        InitializeComponent();
        StateChanged += (_, _) => ApplyPreviewMode();
        _inited = true;
        _fonts = Fonts.SystemFontFamilies
            .Where(f => PromptOutput.HasLetters(new Typeface(f, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal)))
            .Select(f => f.Source).Distinct().OrderBy(n => n).ToList();
        FontBox.ItemsSource = _fonts;
        ResBox.ItemsSource = Settings.ResOptions;
        FpsBox.ItemsSource = Settings.FpsOptions;
        LoadUi();
        LoadStartupScript();
        _loading = false;

        DataObject.AddPastingHandler(Editor, (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            bool was = _loading; _loading = true;
            ScriptIO.Normalize(Editor.Document);
            _loading = was;
            ScriptChanged();
        }));
        _scriptTimer.Tick += (_, _) => { _scriptTimer.Stop(); PushScript(); };
        _uiTimer.Tick += (_, _) => UpdateUi();
        _autosave.Tick += (_, _) => Autosave();
        PreviewKeyDown += OnKey;
        PreviewKeyUp += OnKeyUp;
        SourceInitialized += (_, _) => UseDarkTitleBar();
        Loaded += async (_, _) =>
        {
            UpdateDocInfo(); await StartEngine(); _uiTimer.Start(); _autosave.Start();
        };
        Closing += OnClosing;
    }

    // ================================================================ engine

    private async Task StartEngine()
    {
        _engine = new Engine();
        _engine.Start(_s, _doc);
        if (_engine.Output != null)
        {
            _engine.Output.PreviewReady += (p, d) => Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (_promptMode) { PromptView.Source = _pmShowPrompter ? p : d; UpdateMarginHandles(); }
                else { PrompterPreview.Source = p; DsmPreview.Source = d; }
            });
            ApplyPreviewMode();
            await _engine.StartRemoteAsync(_s.RemotePort, this);
        }
        RefreshVoiceSources();
        UpdateRemoteLink();
        BuildAppJson();
    }

    private async Task RestartOutputs()
    {
        if (_restarting) return;
        _restarting = true;
        try
        {
            SyncFromOutput();
            _s.Save();
            var old = _engine; _engine = null;
            PrompterPreview.Source = DsmPreview.Source = null;
            if (old != null) await Task.Run(async () => await old.DisposeAsync());
            await StartEngine();
            ApplyBtn.IsEnabled = false;
        }
        finally { _restarting = false; }
    }

    /// <summary>Pull values changed live (remote, wheel, keys) back into the settings object.</summary>
    private void SyncFromOutput()
    {
        var o = _engine?.Output;
        if (o == null) return;
        var c = o.CurrentStyle;
        _s.FontSize = c.FontSize; _s.Speed = c.Speed;
        _s.PrompterFlipH = c.PrompterFlipH; _s.PrompterFlipV = c.PrompterFlipV; _s.PrompterSideMargin = c.PrompterSideMargin;
    }

    // ================================================================ script

    private void LoadStartupScript()
    {
        try
        {
            if (File.Exists(AutosavePath))
            {
                ScriptIO.Load(Editor.Document, AutosavePath);
                _path = File.Exists(_s.LastScriptPath) ? _s.LastScriptPath : null;
                _modified = true;
                _doc = ScriptIO.ToDoc(Editor.Document);
                UpdateFileInfo(", restored unsaved changes");
                return;
            }
            if (File.Exists(_s.LastScriptPath))
            {
                ScriptIO.Load(Editor.Document, _s.LastScriptPath);
                _path = _s.LastScriptPath;
                _doc = ScriptIO.ToDoc(Editor.Document);
                UpdateFileInfo();
                return;
            }
        }
        catch (Exception ex) { Log.Write("LoadStartup", ex); }
        Editor.Document.Blocks.Clear();
        ScriptIO.LoadText(Editor.Document, Sample);
        _path = null;
        _doc = ScriptIO.ToDoc(Editor.Document);
        UpdateFileInfo();
    }

    private const string Sample =
        "# Welcome\n" +
        "Good evening everyone, and welcome to the show.\n" +
        "Tonight we're going to take you behind the scenes of a **live production**, from the first idea to the final fade to black.\n" +
        "[Walk to centre stage. Wait for applause.]\n" +
        "# The idea\n" +
        "Every great show starts with a simple question: what do we want the audience to *feel* when they walk out the door?\n" +
        "For us, the answer was wonder, and a little bit of mischief.\n" +
        "# The team\n" +
        "None of this happens without the crew. Camera operators, audio engineers, lighting designers, stage managers, and the people who make sure there's coffee at three in the morning.\n" +
        "[Gesture to the control room]\n" +
        "# Thank you\n" +
        "Thank you for being here tonight. Enjoy the show.\n";

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        ScriptChanged();
    }

    private void ScriptChanged()
    {
        if (!_modified) { _modified = true; UpdateFileInfo(); }
        _scriptTimer.Stop(); _scriptTimer.Start();
    }

    private void PushScript()
    {
        _doc = ScriptIO.ToDoc(Editor.Document);
        _engine?.SetScript(_doc, keepPlace: true);
        UpdateDocInfo();
    }

    private void SetNewScript(Action fill, string? path)
    {
        _loading = true;
        try
        {
            Editor.Document.Blocks.Clear();
            fill();
            Editor.CaretPosition = Editor.Document.ContentStart;
        }
        finally { _loading = false; }
        _path = path; _modified = false;
        _doc = ScriptIO.ToDoc(Editor.Document);
        _engine?.SetScript(_doc, keepPlace: false);
        _lastFollowPara = -1;
        UpdateFileInfo(); UpdateDocInfo();
        DeleteAutosave();
    }

    private bool ConfirmDiscard()
    {
        if (!_modified) return true;
        var r = MessageBox.Show(this, "Save changes to the current script?", "Prompt+", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.Yes) return SaveScript(false);
        return true;
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        SetNewScript(() => Editor.Document.Blocks.Add(new Paragraph()), null);
        Editor.Focus();
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = ScriptIO.OpenFilter, Title = "Open or import a script" };
        if (File.Exists(_s.LastScriptPath)) dlg.InitialDirectory = Path.GetDirectoryName(_s.LastScriptPath);
        if (dlg.ShowDialog(this) != true) return;
        OpenFile(dlg.FileName);
    }

    public void OpenFile(string file)
    {
        try
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            bool native = ext is ".rtf" or ".txt" or ".md";
            SetNewScript(() => ScriptIO.Load(Editor.Document, file), native ? file : null);
            if (native) { _s.LastScriptPath = file; _s.Save(); }
            else UpdateFileInfo($", imported from {Path.GetFileName(file)}");
        }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't open that file:\n" + ex.Message, "Prompt+", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveScript(false);
    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveScript(true);

    private bool SaveScript(bool saveAs)
    {
        var path = _path;
        if (saveAs || path == null)
        {
            var dlg = new SaveFileDialog { Filter = ScriptIO.SaveFilter, Title = "Save script", FileName = path != null ? Path.GetFileNameWithoutExtension(path) : "Script", DefaultExt = ".rtf" };
            if (path != null) { dlg.InitialDirectory = Path.GetDirectoryName(path); dlg.FilterIndex = Path.GetExtension(path).Equals(".rtf", StringComparison.OrdinalIgnoreCase) ? 1 : 2; }
            else if (File.Exists(_s.LastScriptPath)) dlg.InitialDirectory = Path.GetDirectoryName(_s.LastScriptPath);
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }
        try
        {
            bool was = _loading; _loading = true;
            try { ScriptIO.Save(Editor.Document, path); } finally { _loading = was; }
            _path = path; _modified = false;
            _s.LastScriptPath = path; _s.Save();
            DeleteAutosave();
            UpdateFileInfo(", saved");
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't save:\n" + ex.Message, "Prompt+", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void Autosave()
    {
        if (!_modified) return;
        try
        {
            Directory.CreateDirectory(Settings.Dir);
            bool was = _loading; _loading = true;
            try { ScriptIO.Save(Editor.Document, AutosavePath); } finally { _loading = was; }
        }
        catch (Exception ex) { Log.Write("Autosave", ex); }
    }

    private static void DeleteAutosave() { try { File.Delete(AutosavePath); } catch { } }

    private void UpdateFileInfo(string note = "")
    {
        string name = _path != null ? Path.GetFileName(_path) : "Untitled script";
        FileInfo.Text = (_modified ? "● " : "") + name + note;
        Title = $"Prompt+ — {name}{(_modified ? " •" : "")}";
    }

    private void UpdateDocInfo()
    {
        int words = _doc.Paragraphs.Where(p => !p.Direction).Sum(p => NotesDoc.TextOf(p).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
        int sections = _doc.Paragraphs.Count(p => p.Heading);
        var t = TimeSpan.FromMinutes(words / 150.0);
        DocInfo.Text = $"{words:N0} words, ~{(t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss"))} at 150 wpm, {sections} section{(sections == 1 ? "" : "s")}";
    }

    // ---- formatting
    private void Bold_Click(object sender, RoutedEventArgs e) { EditingCommands.ToggleBold.Execute(null, Editor); Editor.Focus(); }
    private void Italic_Click(object sender, RoutedEventArgs e) { EditingCommands.ToggleItalic.Execute(null, Editor); Editor.Focus(); }
    private void Underline_Click(object sender, RoutedEventArgs e) { EditingCommands.ToggleUnderline.Execute(null, Editor); Editor.Focus(); }

    private void Color_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string;
        Brush b = string.IsNullOrEmpty(tag) ? Editor.Foreground : new SolidColorBrush((Color)ColorConverter.ConvertFromString(tag));
        Editor.Selection.ApplyPropertyValue(TextElement.ForegroundProperty, b);
        Editor.Focus();
        ScriptChanged();
    }

    private static TextPointer PosAt(Paragraph p, int chars)
    {
        var tp = p.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        for (int i = 0; i < chars; i++) tp = tp.GetNextInsertionPosition(LogicalDirection.Forward) ?? tp;
        return tp;
    }

    private static string ParaText(Paragraph p) => new TextRange(p.ContentStart, p.ContentEnd).Text;

    private void Heading_Click(object sender, RoutedEventArgs e)
    {
        var p = Editor.CaretPosition.Paragraph;
        if (p == null) return;
        var text = ParaText(p);
        var m = System.Text.RegularExpressions.Regex.Match(text, @"^\s*#+\s*");
        if (m.Success) new TextRange(p.ContentStart, PosAt(p, m.Length)).Text = "";
        else p.ContentStart.GetInsertionPosition(LogicalDirection.Forward).InsertTextInRun("# ");
        Editor.Focus();
    }

    private void Direction_Click(object sender, RoutedEventArgs e)
    {
        var p = Editor.CaretPosition.Paragraph;
        if (p == null) return;
        var t = ParaText(p);
        var trimmed = t.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 1)
        {
            int lead = t.IndexOf('['), tail = t.LastIndexOf(']');
            new TextRange(PosAt(p, tail), PosAt(p, tail + 1)).Text = "";
            new TextRange(PosAt(p, lead), PosAt(p, lead + 1)).Text = "";
        }
        else
        {
            p.ContentEnd.GetInsertionPosition(LogicalDirection.Backward).InsertTextInRun("]");
            p.ContentStart.GetInsertionPosition(LogicalDirection.Forward).InsertTextInRun("[");
        }
        Editor.Focus();
    }

    private void FromCursor_Click(object sender, RoutedEventArgs e) => PromptFromCursor();

    private void PromptFromCursor()
    {
        var p = Editor.CaretPosition.Paragraph;
        if (p == null) return;
        int idx = ScriptIO.Flat(Editor.Document).IndexOf(p);
        if (idx < 0) return;
        if (_scriptTimer.IsEnabled) { _scriptTimer.Stop(); PushScript(); }
        _engine?.Output?.JumpToParagraph(idx);
        _lastFollowPara = idx;
    }

    private void EditorFollows_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.EditorFollows = EditorFollows.IsChecked == true; _s.Save();
    }

    // ================================================================ transport

    private PromptOutput? Out => _engine?.Output;

    private void Play_Click(object sender, RoutedEventArgs e) => SetPromptMode(true);
    private void Top_Click(object sender, RoutedEventArgs e) => Out?.Top();
    private void PrevSection_Click(object sender, RoutedEventArgs e) => Out?.Section(-1);
    private void NextSection_Click(object sender, RoutedEventArgs e) => Out?.Section(1);

    private bool _syncingSliders;
    private void Speed_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateValueLabels();
        if (_loading || _syncingSliders) return;
        _s.Speed = Math.Round(SpeedSlider.Value);
        Out?.SetAuto(null, _s.Speed);
    }

    private void Size_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateValueLabels();
        if (_loading || _syncingSliders) return;
        _s.FontSize = Math.Round(SizeSlider.Value);
        Out?.SetFontSize(_s.FontSize);
    }

    private void Preview_Wheel(object sender, MouseWheelEventArgs e)
    {
        int notches = e.Delta / 120;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) Out?.FontStep(Math.Sign(notches));
        else for (int i = 0; i < Math.Abs(notches); i++) Out?.Line(-Math.Sign(notches));   // edit mode: the wheel moves the text, it doesn't run it
        e.Handled = true;
    }

    private void ChangeSpeed(double delta, bool play = false)
    {
        double v = Math.Clamp((Out?.Status.AutoSpeed ?? _s.Speed) + delta, SpeedSlider.Minimum, SpeedSlider.Maximum);
        _s.Speed = v;
        Out?.SetAuto(play && v != 0 ? true : null, v);
    }

    // ================================================================ QPrompt-style speed steps
    private double StepUnit => _s.StepBase * (_s.OutputHeight / 1080.0);
    private double StepSpeed(int step) => Math.Sign(step) * StepUnit * Math.Pow(Math.Abs(step), 1.15);
    private int StepOf(double speed) => Math.Abs(speed) < 1 ? 0 : Math.Sign(speed) * (int)Math.Round(Math.Pow(Math.Abs(speed) / StepUnit, 1 / 1.15));

    /// <summary>One speed step faster (+) or slower (−). From a stop, the first step down starts it rolling.</summary>
    private void StepBy(int d)
    {
        var st = Out?.Status; if (st == null) return;
        int cur = st.AutoPlaying ? StepOf(st.AutoSpeed) : 0;
        int dir = st.AutoSpeed < 0 ? -1 : 1;
        int mag = Math.Clamp(Math.Abs(cur) + d, 0, 20);
        if (mag == 0) { Out!.SetAuto(false, null); return; }
        double v = Math.Clamp(dir * StepSpeed(mag), SpeedSlider.Minimum, SpeedSlider.Maximum);
        _s.Speed = v;
        Out!.SetAuto(true, v);
    }

    /// <summary>Space: run/stop. Starting from a standstill uses the start step (3, like QPrompt).</summary>
    private void RunStop()
    {
        var st = Out?.Status; if (st == null) return;
        if (!st.AutoPlaying && Math.Abs(st.AutoSpeed) < 1) Out!.SetAuto(true, StepSpeed(_s.StartStep));
        else Out!.TogglePlay();
    }

    // hold R = rewind, hold F = fast-forward; letting go returns to what it was doing
    private (bool playing, double speed)? _held;
    private void HoldFast(int dir)
    {
        var st = Out?.Status; if (st == null) return;
        _held ??= (st.AutoPlaying, st.AutoSpeed);
        Out!.SetAuto(true, dir * StepSpeed(14));
    }
    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (_held is { } h && (e.Key == Key.R || e.Key == Key.F))
        {
            Out?.SetAuto(h.playing, h.speed == 0 ? StepSpeed(_s.StartStep) : h.speed);
            _held = null; e.Handled = true;
        }
    }

    // ---- bottom bar
    private bool _pmSyncing;
    private void SyncPmBar()
    {
        _pmSyncing = true;
        PmSize.Value = SizeSlider.Value; PmSpacing.Value = SpacingSlider.Value;
        PmWidth.Value = 100 - _s.PrompterSideMargin / (_s.OutputWidth * 0.4) * 100;
        PmShade.IsChecked = _s.ShadeReadingRegion;
        _pmSyncing = false;
    }
    private void PmSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) { if (!_pmSyncing) SizeSlider.Value = e.NewValue; UpdateMarginHandles(); }
    private void PmSpacing_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) { if (!_pmSyncing) SpacingSlider.Value = e.NewValue; UpdateMarginHandles(); }
    private void PmWidth_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_pmSyncing) return;
        _s.PrompterSideMargin = Math.Round((100 - e.NewValue) / 100 * _s.OutputWidth * 0.4);
        Out?.SetPrompter(null, null, _s.PrompterSideMargin);
        bool was = _loading; _loading = true; MarginSlider.Value = _s.PrompterSideMargin; _loading = was;
        UpdateMarginHandles(); _s.Save();
    }
    private void PmOptions_Click(object sender, RoutedEventArgs e)
    {
        _s.ShadeReadingRegion = PmShade.IsChecked == true;
        _s.Save(); UpdateMarginHandles(); Keyboard.Focus(PromptMode);
    }

    // ================================================================ prompt mode

    private bool _promptMode, _pmShowPrompter = true, _fullScreen, _pmEditShown;
    private WindowState _prevState; private WindowStyle _prevStyle; private ResizeMode _prevResize;

    public void EnterPromptMode() => SetPromptMode(true);
    private void PromptMode_Click(object sender, RoutedEventArgs e) => SetPromptMode(true);
    private void PmExit_Click(object sender, RoutedEventArgs e) => SetPromptMode(false);
    private void PmFull_Click(object sender, RoutedEventArgs e) { SetFullScreen(!_fullScreen); PromptMode.Focus(); }
    private void PmFeed_Click(object sender, RoutedEventArgs e)
    {
        _pmShowPrompter = !_pmShowPrompter;
        PmFeedBtn.Content = _pmShowPrompter ? "Showing: Prompter" : "Showing: DSM";
        ApplyPreviewMode();
        UpdateMarginHandles();
        Keyboard.Focus(PromptMode);
    }

    private void SetPromptMode(bool on)
    {
        if (on == _promptMode) return;
        _promptMode = on;
        PromptMode.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) { SyncPmBar(); Keyboard.ClearFocus(); PromptMode.Focus(); Keyboard.Focus(PromptMode); }
        else { ShowEditPanel(false, 0); if (_fullScreen) SetFullScreen(false); Out?.SetAuto(false, null); }   // the prompter only runs in prompter mode
        ApplyPreviewMode();
        UpdateUi();
    }

    /// <summary>Prompt mode wants one big, smooth picture; the normal window wants two small ones.</summary>
    private void ApplyPreviewMode()
    {
        var o = Out; if (o == null) return;
        if (WindowState == WindowState.Minimized) { o.PreviewInterval = 3600f; return; }   // nobody sees it: don't draw it
        if (_promptMode) { o.PreviewScale = 0.5f; o.PreviewInterval = 0.033f; o.PreviewOnly = _pmShowPrompter ? 1 : 2; }
        else { o.PreviewScale = 0.25f; o.PreviewInterval = 0.066f; o.PreviewOnly = 0; }
    }

    private void SetFullScreen(bool on)
    {
        if (on == _fullScreen) return;
        _fullScreen = on;
        if (on)
        {
            _prevState = WindowState; _prevStyle = WindowStyle; _prevResize = ResizeMode;
            WindowState = WindowState.Normal;   // re-maximise without chrome so it covers the taskbar
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = _prevStyle; ResizeMode = _prevResize;
            WindowState = _prevState;
        }
    }

    private void PromptMode_Wheel(object sender, MouseWheelEventArgs e)
    {
        int notches = e.Delta / 120;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) Out?.FontStep(Math.Sign(notches));
        else StepBy(-notches * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 3 : 1));   // QPrompt-style dial: wheel down = one step faster
        e.Handled = true;
    }

    // ---- hold and drag = move the text (works while it's scrolling); a plain click = run/pause
    private double _dragStartY, _dragLastY;
    private bool _dragMoved;

    private void PmView_Down(object sender, MouseButtonEventArgs e)
    {
        Keyboard.Focus(PromptMode);
        _dragStartY = _dragLastY = e.GetPosition(PmViewArea).Y;
        _dragMoved = false;
        PmViewArea.CaptureMouse();
        e.Handled = true;
    }

    private void PmView_Move(object sender, MouseEventArgs e)
    {
        if (!PmViewArea.IsMouseCaptured) return;
        double y = e.GetPosition(PmViewArea).Y;
        if (!_dragMoved && Math.Abs(y - _dragStartY) > 5) _dragMoved = true;
        if (_dragMoved && PromptView.ActualHeight > 1)
        {
            double outPerScreen = _s.OutputHeight / PromptView.ActualHeight;
            Out?.DragBy(-(y - _dragLastY) * outPerScreen, dsm: !_pmShowPrompter);   // drag down = text moves down
        }
        _dragLastY = y;
    }

    private void PmView_Up(object sender, MouseButtonEventArgs e)
    {
        if (!PmViewArea.IsMouseCaptured) return;
        PmViewArea.ReleaseMouseCapture();
        if (!_dragMoved) Out?.TogglePlay();
        e.Handled = true;
    }

    private void PmView_SizeChanged(object sender, SizeChangedEventArgs e) { UpdateMarginHandles(); LayoutEditOverlay(); }

    // ---- draggable prompter margins (Prompter view only)
    private string? _marginDrag;
    private DateTime _lastMarginPush;

    private double LiveMargin => _marginDrag != null ? _s.PrompterSideMargin : (Out?.CurrentStyle.PrompterSideMargin ?? _s.PrompterSideMargin);

    private void UpdateMarginHandles()
    {
        bool show = _promptMode && _pmShowPrompter && PromptView.Source != null && PromptView.ActualWidth > 1;
        PmMarginL.Visibility = PmMarginR.Visibility = PmPointerL.Visibility = PmPointerR.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PmShadeTop.Visibility = PmShadeBottom.Visibility = show && _s.ShadeReadingRegion ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        var tl = PromptView.TranslatePoint(new Point(0, 0), PmMarginCanvas);
        // reading line: pointers on both edges (and optional shading above and below), as in QPrompt
        double lineY = tl.Y + _s.ReadingLine * PromptView.ActualHeight;
        double band = (Out?.CurrentStyle.FontSize ?? _s.FontSize) * _s.LineSpacing * 1.2 * PromptView.ActualHeight / _s.OutputHeight;
        double psc = PromptView.ActualWidth / _s.OutputWidth, pm = LiveMargin;
        Canvas.SetLeft(PmPointerL, Math.Max(tl.X, tl.X + pm * psc - 52)); Canvas.SetTop(PmPointerL, lineY - 16);
        Canvas.SetLeft(PmPointerR, Math.Min(tl.X + PromptView.ActualWidth - 26, tl.X + (_s.OutputWidth - pm) * psc + 26)); Canvas.SetTop(PmPointerR, lineY - 16);
        PmShadeTop.Width = PmShadeBottom.Width = PromptView.ActualWidth;
        Canvas.SetLeft(PmShadeTop, tl.X); Canvas.SetLeft(PmShadeBottom, tl.X);
        Canvas.SetTop(PmShadeTop, tl.Y); PmShadeTop.Height = Math.Max(0, lineY - band / 2 - tl.Y);
        Canvas.SetTop(PmShadeBottom, lineY + band / 2); PmShadeBottom.Height = Math.Max(0, tl.Y + PromptView.ActualHeight - (lineY + band / 2));
        double sc = PromptView.ActualWidth / _s.OutputWidth, m = LiveMargin;
        PmMarginL.Height = PmMarginR.Height = PromptView.ActualHeight;
        Canvas.SetTop(PmMarginL, tl.Y); Canvas.SetTop(PmMarginR, tl.Y);
        Canvas.SetLeft(PmMarginL, tl.X + m * sc - PmMarginL.Width);
        Canvas.SetLeft(PmMarginR, tl.X + (_s.OutputWidth - m) * sc);
    }

    private void PmMargin_Down(object sender, MouseButtonEventArgs e)
    {
        _marginDrag = (string)((FrameworkElement)sender).Tag;
        _s.PrompterSideMargin = LiveMarginFromOutput();
        ((UIElement)sender).CaptureMouse();
        PmMarginLabel.Visibility = Visibility.Visible;
        PmMarginText.Text = $"Side margins {_s.PrompterSideMargin:0} px";
        e.Handled = true;
    }

    private double LiveMarginFromOutput() => Out?.CurrentStyle.PrompterSideMargin ?? _s.PrompterSideMargin;

    private void PmMargin_Move(object sender, MouseEventArgs e)
    {
        if (_marginDrag == null || !((UIElement)sender).IsMouseCaptured) return;
        double x = e.GetPosition(PromptView).X, sc = PromptView.ActualWidth / _s.OutputWidth;
        if (sc <= 0) return;
        double m = _marginDrag == "L" ? x / sc : (PromptView.ActualWidth - x) / sc;
        _s.PrompterSideMargin = Math.Round(Math.Clamp(m, 0, _s.OutputWidth * 0.4));
        PmMarginText.Text = $"Side margins {_s.PrompterSideMargin:0} px";
        UpdateMarginHandles();
        if ((DateTime.UtcNow - _lastMarginPush).TotalMilliseconds > 70)
        {
            _lastMarginPush = DateTime.UtcNow;
            Out?.SetPrompter(null, null, _s.PrompterSideMargin);
        }
        e.Handled = true;
    }

    private void PmMargin_Up(object sender, MouseButtonEventArgs e)
    {
        if (_marginDrag == null) return;
        ((UIElement)sender).ReleaseMouseCapture();
        Out?.SetPrompter(null, null, _s.PrompterSideMargin);
        _marginDrag = null;
        PmMarginLabel.Visibility = Visibility.Collapsed;
        bool was = _loading; _loading = true; MarginSlider.Value = _s.PrompterSideMargin; _loading = was;
        UpdateValueLabels(); _s.Save(); BuildAppJson();
        e.Handled = true;
    }

    // ---- edit the script while paused, right on the prompter picture
    private (FontFamily font, double size, Brush fg, Brush bg, Thickness pad, double lineH, ScrollBarVisibility bar, Thickness page)? _edSaved;
    private double _edScrollStart;

    private void ShowEditPanel(bool on, int para)
    {
        if (on == _pmEditShown) return;
        _pmEditShown = on;
        if (on)
        {
            _edSaved = (Editor.FontFamily, Editor.FontSize, Editor.Foreground, Editor.Background, Editor.Padding, Editor.Document.LineHeight, Editor.VerticalScrollBarVisibility, Editor.Document.PagePadding);
            EditorHost.Child = null; PmEditHost.Child = Editor;
            PmEditHost.Visibility = Visibility.Visible;
            _edLayoutKey = ""; _edAlignPara = para;
            LayoutEditOverlay();
        }
        else
        {
            // if the script was scrolled while paused, carry on from the line now at the reading line
            if (Math.Abs(Editor.VerticalOffset - _edScrollStart) > 2 && PmEditHost.Height > 0)
            {
                var pos = Editor.GetPositionFromPoint(new Point(PmEditHost.Width / 2, _s.ReadingLine * PmEditHost.Height), true);
                int idx = pos?.Paragraph is { } p ? ScriptIO.Flat(Editor.Document).IndexOf(p) : -1;
                if (idx >= 0)
                {
                    if (_scriptTimer.IsEnabled) { _scriptTimer.Stop(); PushScript(); }
                    Out?.JumpToParagraph(idx); _lastFollowPara = idx;
                }
            }
            if (Editor.IsKeyboardFocusWithin && _promptMode) Keyboard.Focus(PromptMode);
            PmEditHost.Child = null; PmEditHost.Visibility = Visibility.Collapsed;
            if (_edSaved is { } s)
            {
                Editor.FontFamily = s.font; Editor.FontSize = s.size; Editor.Foreground = s.fg; Editor.Background = s.bg;
                Editor.Padding = s.pad; Editor.Document.LineHeight = s.lineH; Editor.VerticalScrollBarVisibility = s.bar; Editor.Document.PagePadding = s.page;
            }
            EditorHost.Child = Editor;
        }
    }

    /// <summary>Size and style the editor to match the prompter picture: same font, size, spacing, margins and colours.</summary>
    private string _edLayoutKey = "";
    private int _edAlignPara = -1;

    private void LayoutEditOverlay()
    {
        if (!_pmEditShown || PromptView.Source == null || PromptView.ActualWidth < 2) return;
        var tl = PromptView.TranslatePoint(new Point(0, 0), PmViewArea);
        double w = PromptView.ActualWidth, h = PromptView.ActualHeight, sc = h / _s.OutputHeight;
        double fs = (Out?.CurrentStyle.FontSize ?? _s.FontSize) * sc, m = LiveMargin * PromptView.ActualWidth / _s.OutputWidth;
        string key = $"{tl.X:0}|{tl.Y:0}|{w:0}|{h:0}|{fs:0.0}|{m:0}|{_s.Font}|{_s.LineSpacing}|{_s.TextColor}|{_s.BackColor}";
        if (key == _edLayoutKey) return;
        _edLayoutKey = key;
        PmEditHost.Margin = new Thickness(tl.X, tl.Y, 0, 0); PmEditHost.Width = w; PmEditHost.Height = h;
        PmEditHost.Background = new SolidColorBrush(Parse(_s.BackColor, Colors.Black));
        Editor.FontFamily = new FontFamily(_s.Font); Editor.FontSize = Math.Max(6, fs);
        Editor.Foreground = new SolidColorBrush(Parse(_s.TextColor, Colors.White)); Editor.Background = Brushes.Transparent;
        // lead-in above the first line and run-out below the last, like the prompter, so any line can sit on the reading line
        Editor.Padding = new Thickness(0);
        Editor.Document.PagePadding = new Thickness(m, Math.Max(0, _s.ReadingLine * h - fs * 0.85), m, h * (1 - _s.ReadingLine));
        Editor.Document.LineHeight = Math.Max(6, fs * _s.LineSpacing);
        Editor.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        // first layout after pausing: put the paused paragraph on the reading line, where the prompter had it
        int para = _edAlignPara; _edAlignPara = -1;
        var flat = ScriptIO.Flat(Editor.Document);
        if (para >= 0 && para < flat.Count)
        {
            Editor.CaretPosition = flat[para].ContentStart;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                var r = flat[para].ContentStart.GetCharacterRect(LogicalDirection.Forward);
                if (!r.IsEmpty) Editor.ScrollToVerticalOffset(Math.Max(0, Editor.VerticalOffset + r.Top - _s.ReadingLine * PmEditHost.Height + r.Height * 0.2));
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _edScrollStart = Editor.VerticalOffset);
            });
        }
    }

    private static Color Parse(string hex, Color fallback) { try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return fallback; } }

    // ================================================================ find (Ctrl+F)
    private List<(TextPointer start, TextPointer end, int para)> _hits = new();
    private int _hit = -1;

    private void OpenFind()
    {
        var sel = Editor.Selection.Text.Trim();
        if (sel.Length is > 0 and < 60 && !sel.Contains('\n')) FindBox.Text = sel;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(); Keyboard.Focus(FindBox); FindBox.SelectAll();
        RunFind(keepPlace: true);
    }

    private void CloseFind()
    {
        FindBar.Visibility = Visibility.Collapsed;
        if (_promptMode) Keyboard.Focus(PromptMode); else Editor.Focus();
    }

    private void FindBox_Changed(object sender, TextChangedEventArgs e) => RunFind(keepPlace: true);
    private void FindNext_Click(object sender, RoutedEventArgs e) => Step(1);
    private void FindPrev_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFind();

    /// <summary>All matches in the script (case-insensitive); keepPlace starts from the caret.</summary>
    private void RunFind(bool keepPlace)
    {
        _hits.Clear(); _hit = -1;
        string q = FindBox.Text;
        if (q.Length == 0) { FindCount.Text = ""; return; }
        var flat = ScriptIO.Flat(Editor.Document);
        for (int pi = 0; pi < flat.Count; pi++)
        {
            // walk the paragraph's text runs, keeping a map from character index to TextPointer
            var text = new System.Text.StringBuilder(); var map = new List<TextPointer>();
            for (var tp = flat[pi].ContentStart; tp != null && tp.CompareTo(flat[pi].ContentEnd) < 0; tp = tp.GetNextContextPosition(LogicalDirection.Forward))
            {
                if (tp.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text) continue;
                string run = tp.GetTextInRun(LogicalDirection.Forward);
                for (int k = 0; k < run.Length; k++) { text.Append(run[k]); map.Add(tp.GetPositionAtOffset(k)!); }
                map.Add(tp.GetPositionAtOffset(run.Length)!); text.Append('\u0001');   // run boundary (never matches)
                map.RemoveAt(map.Count - 1); map.Add(tp.GetPositionAtOffset(run.Length)!);
            }
            string s = text.ToString();
            for (int i = s.IndexOf(q, StringComparison.OrdinalIgnoreCase); i >= 0; i = s.IndexOf(q, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                int endIdx = i + q.Length;
                if (endIdx > map.Count) break;
                var end = endIdx < map.Count ? map[endIdx] : flat[pi].ContentEnd;
                _hits.Add((map[i], endIdx - 1 < map.Count ? map[endIdx - 1].GetPositionAtOffset(1) ?? end : end, pi));
            }
        }
        if (_hits.Count == 0) { FindCount.Text = "no match"; return; }
        _hit = keepPlace ? Math.Max(0, _hits.FindIndex(h => h.start.CompareTo(Editor.CaretPosition) >= 0)) : 0;
        Show();
    }

    private void Step(int dir)
    {
        if (_hits.Count == 0) { RunFind(false); return; }
        _hit = (_hit + dir + _hits.Count) % _hits.Count;
        Show();
    }

    /// <summary>Select the match in the script and bring the prompter to it (unless it's running).</summary>
    private void Show()
    {
        var h = _hits[_hit];
        FindCount.Text = $"{_hit + 1} of {_hits.Count}";
        Editor.Selection.Select(h.start, h.end);
        h.start.Paragraph?.BringIntoView();
        if (Out?.Status.AutoPlaying != true)
        {
            if (_scriptTimer.IsEnabled) { _scriptTimer.Stop(); PushScript(); }
            Out?.JumpToParagraph(h.para);
            _lastFollowPara = h.para;
        }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl && e.Key == Key.F) { OpenFind(); e.Handled = true; return; }
        if (FindBar.Visibility == Visibility.Visible && FindBox.IsKeyboardFocused)
        {
            if (e.Key == Key.Escape) { CloseFind(); e.Handled = true; }
            else if (e.Key == Key.Enter) { Step(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; }
            else if (e.Key == Key.F3) { Step(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; }
            return;   // typing in the find box: no prompter keys
        }
        if (e.Key == Key.F3 && _hits.Count > 0) { Step(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; return; }
        if (e.Key == Key.F9) { SetPromptMode(!_promptMode); e.Handled = true; return; }
        if (_promptMode)
        {
            bool editing = Editor.IsKeyboardFocusWithin;
            if (e.Key == Key.Escape)
            {
                if (editing) { Keyboard.Focus(PromptMode); }   // leave the editor, stay in prompt mode
                else SetPromptMode(false);
                e.Handled = true; return;
            }
            if (editing) return;
            if (e.Key == Key.F11) { SetFullScreen(!_fullScreen); e.Handled = true; return; }
            if (e.Key == Key.Up || e.Key == Key.Down)
            {   // QPrompt-style speed steps: down = one step faster, up = one step slower (Shift = 3 steps)
                StepBy((e.Key == Key.Down ? 1 : -1) * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 3 : 1));
                e.Handled = true; return;
            }
            if (e.Key == Key.Space) { RunStop(); e.Handled = true; return; }
            if (!ctrl && (e.Key == Key.R || e.Key == Key.F)) { if (!e.IsRepeat) HoldFast(e.Key == Key.F ? 1 : -1); e.Handled = true; return; }
            if (!ctrl && e.Key == Key.I) { var st = Out?.Status; if (st != null) Out!.SetAuto(null, -st.AutoSpeed); e.Handled = true; return; }
            // QPrompt-style: Page Up/Down skip a screen, Ctrl+Page Up/Down jump between sections, Ctrl+P pauses
            if (e.Key is Key.PageUp or Key.PageDown)
            {
                int dir = e.Key == Key.PageDown ? 1 : -1;
                if (ctrl) Out?.Section(dir); else Out?.Page(dir);
                e.Handled = true; return;
            }
            if (ctrl && e.Key == Key.P) { Out?.SetAuto(false, null); e.Handled = true; return; }
        }
        if (ctrl && e.Key == Key.S) { SaveScript(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)); e.Handled = true; return; }
        if (ctrl && e.Key == Key.O) { Open_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        if (ctrl && e.Key == Key.N) { New_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.F5: if (_promptMode) RunStop(); e.Handled = true; return;
            case Key.F6: if (_promptMode) StepBy(-1); e.Handled = true; return;
            case Key.F7: if (_promptMode) StepBy(1); e.Handled = true; return;
            case Key.F8: PromptFromCursor(); e.Handled = true; return;
        }

        bool typing = Editor.IsKeyboardFocusWithin || Keyboard.FocusedElement is TextBox or ComboBox or Slider;
        if (Editor.IsKeyboardFocusWithin && e.Key == Key.Escape) { Keyboard.ClearFocus(); FocusManager.SetFocusedElement(this, PlayBtn); PlayBtn.Focus(); e.Handled = true; return; }
        if (typing) return;
        switch (e.Key)
        {
            case Key.Space: return;   // runs only in prompter mode (F9)
            case Key.Up: Out?.Line(-1); break;
            case Key.Down: Out?.Line(1); break;
            case Key.Left: Out?.Line(-1); break;
            case Key.Right: Out?.Line(1); break;
            case Key.PageUp: Out?.Section(-1); break;
            case Key.PageDown: Out?.Section(1); break;
            case Key.Home: Out?.Top(); break;
            case Key.End: Out?.Bottom(); break;
            case Key.OemPlus: case Key.Add: Out?.FontStep(1); break;
            case Key.OemMinus: case Key.Subtract: Out?.FontStep(-1); break;
            default: return;
        }
        e.Handled = true;
    }

    // ================================================================ settings <-> UI

    private static void Select(ComboBox box, string tag)
    {
        foreach (var it in box.Items)
        {
            var t = it is ComboBoxItem ci ? ci.Tag?.ToString() : it?.ToString();
            if (string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)) { box.SelectedItem = it; return; }
        }
        if (box.Items.Count > 0 && box.SelectedIndex < 0) box.SelectedIndex = 0;
    }
    private static string TagOf(ComboBox box) => box.SelectedItem is ComboBoxItem ci ? ci.Tag?.ToString() ?? "" : box.SelectedItem?.ToString() ?? "";

    private void LoadUi()
    {
        bool was = _loading; _loading = true;
        FontBox.SelectedItem = _fonts.FirstOrDefault(f => f == _s.Font) ?? "Segoe UI";
        SpacingSlider.Value = _s.LineSpacing;
        ReadLineSlider.Value = _s.ReadingLine;
        TextColorPick.Hex = _s.TextColor; BackColorPick.Hex = _s.BackColor;
        HeadingColorPick.Hex = _s.HeadingColor; DirectionColorPick.Hex = _s.DirectionColor;
        MarkerOn.IsChecked = _s.ReadingMarker; MarkerColorPick.Hex = _s.MarkerColor;
        DsmTextSlider.Value = _s.DsmTextScale;
        SpeedSlider.Value = _s.Speed; SizeSlider.Value = _s.FontSize;
        PrompterOn.IsChecked = _s.PrompterEnabled; PrompterName.Text = _s.PrompterName;
        FlipH.IsChecked = _s.PrompterFlipH; FlipV.IsChecked = _s.PrompterFlipV;
        MarginSlider.Maximum = _s.OutputWidth * 0.4; MarginSlider.Value = _s.PrompterSideMargin;
        DsmOn.IsChecked = _s.DsmEnabled; DsmName.Text = _s.DsmName;
        DsmMarginSlider.Value = _s.DsmMargin; InfoBarOn.IsChecked = _s.DsmInfoBar;
        VoiceOn.IsChecked = _s.VoiceFollowEnabled;
        Select(VoiceMode, _s.VoiceFollowMode);
        VoiceMatch.Value = _s.VoiceMatchThreshold; VoiceSens.Value = _s.VoiceSensitivity; VoiceSpeed.Value = _s.VoiceSpeedScale;
        Select(ResBox, $"{_s.OutputWidth}x{_s.OutputHeight}");
        Select(FpsBox, _s.Fps);
        PortBox.Text = _s.RemotePort.ToString();
        EditorFollows.IsChecked = _s.EditorFollows;
        UpdateValueLabels();
        _loading = was;
    }

    private void ReadStyle()
    {
        _s.Font = FontBox.SelectedItem as string ?? "Segoe UI";
        _s.LineSpacing = Math.Round(SpacingSlider.Value, 2);
        _s.ReadingLine = Math.Round(ReadLineSlider.Value, 2);
        _s.TextColor = TextColorPick.Hex; _s.BackColor = BackColorPick.Hex;
        _s.HeadingColor = HeadingColorPick.Hex; _s.DirectionColor = DirectionColorPick.Hex;
        _s.ReadingMarker = MarkerOn.IsChecked == true; _s.MarkerColor = MarkerColorPick.Hex;
        _s.DsmTextScale = Math.Round(DsmTextSlider.Value, 2);
        _s.DsmMargin = Math.Round(DsmMarginSlider.Value);
        _s.DsmInfoBar = InfoBarOn.IsChecked == true;
    }

    private void UpdateValueLabels()
    {
        if (!_inited) return;
        SpeedVal.Text = $"{SpeedSlider.Value:0} px/s";
        SizeVal.Text = $"{SizeSlider.Value:0} px";
        SpacingVal.Text = $"{SpacingSlider.Value:0.00}×";
        ReadLineVal.Text = $"{ReadLineSlider.Value * 100:0}%";
        MarginVal.Text = $"{MarginSlider.Value:0} px";
        DsmMarginVal.Text = $"{DsmMarginSlider.Value:0} px";
        VoiceMatchVal.Text = $"{VoiceMatch.Value:0}%";
        VoiceSensVal.Text = $"{VoiceSens.Value:0} dB";
        VoiceSpeedVal.Text = $"{VoiceSpeed.Value:0.00}×";
        DsmTextVal.Text = $"{DsmTextSlider.Value:0.00}×";
        DsmScaleInfo.Text = $"DSM text is {DsmTextSlider.Value:0.00}× the prompter size (≈{SizeSlider.Value * DsmTextSlider.Value:0} px) and fills the full width. " +
                            "It has its own line breaks but follows the prompter word for word, and the prompter's margins never change it.";
    }

    private void Style_Changed(object sender, EventArgs e)
    {
        UpdateValueLabels();
        if (_loading || !IsLoaded) return;
        SyncFromOutput();
        ReadStyle();
        Out?.ApplyStyle(_s);
        _s.Save();
        BuildAppJson();
    }

    private void Prompter_Changed(object sender, EventArgs e)
    {
        UpdateValueLabels();
        if (_loading || !IsLoaded) return;
        _s.PrompterFlipH = FlipH.IsChecked == true; _s.PrompterFlipV = FlipV.IsChecked == true;
        _s.PrompterSideMargin = Math.Round(MarginSlider.Value);
        Out?.SetPrompter(_s.PrompterFlipH, _s.PrompterFlipV, _s.PrompterSideMargin);
        _s.Save();
        BuildAppJson();
    }

    private void Output_Changed(object sender, EventArgs e)
    {
        if (_loading || !IsLoaded) return;
        ApplyBtn.IsEnabled = true;
    }

    private void ReadOutputs()
    {
        _s.PrompterEnabled = PrompterOn.IsChecked == true;
        _s.PrompterName = string.IsNullOrWhiteSpace(PrompterName.Text) ? "Prompt+ Prompter" : PrompterName.Text.Trim();
        _s.DsmEnabled = DsmOn.IsChecked == true;
        _s.DsmName = string.IsNullOrWhiteSpace(DsmName.Text) ? "Prompt+ DSM" : DsmName.Text.Trim();
        var res = (ResBox.SelectedItem as string ?? "1920x1080").Split('x');
        _s.OutputWidth = int.Parse(res[0]); _s.OutputHeight = int.Parse(res[1]);
        _s.Fps = FpsBox.SelectedItem as string ?? "59.94";
        if (int.TryParse(PortBox.Text, out var port) && port is > 0 and < 65536) _s.RemotePort = port;
        MarginSlider.Maximum = _s.OutputWidth * 0.4;
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        ReadOutputs();
        await RestartOutputs();
    }

    // ---- voice follow
    private void Voice_Changed(object sender, EventArgs e)
    {
        UpdateValueLabels();
        if (_loading || !IsLoaded) return;
        _s.VoiceFollowEnabled = VoiceOn.IsChecked == true;
        _s.VoiceFollowMode = TagOf(VoiceMode) is { Length: > 0 } m ? m : "words";
        _s.VoiceSource = (VoiceSource.SelectedItem as Dev)?.Id ?? "";
        _s.VoiceMatchThreshold = Math.Round(VoiceMatch.Value);
        _s.VoiceSensitivity = Math.Round(VoiceSens.Value);
        _s.VoiceSpeedScale = Math.Round(VoiceSpeed.Value, 2);
        VoiceSpeed.IsEnabled = _s.VoiceFollowMode == "pace";
        VoiceMatch.IsEnabled = _s.VoiceFollowMode != "pace";
        _engine?.Voice?.Configure(_s);
        _s.Save();
        BuildAppJson();
    }

    private void RefreshVoiceSources()
    {
        _lastVoiceScan = DateTime.UtcNow;
        var keep = _s.VoiceSource;
        _voiceSources = Capture.VoiceFollow.ListSources().Select(x => new Dev(x.id, x.name)).ToList();
        bool was = _loading; _loading = true;
        var hit = _voiceSources.FirstOrDefault(d => d.Id == keep);
        if (hit == null && !string.IsNullOrEmpty(keep)) { hit = new Dev(keep, Capture.VoiceFollow.Label(keep) + " (offline)"); _voiceSources.Add(hit); }
        VoiceSource.ItemsSource = _voiceSources;
        VoiceSource.SelectedItem = hit ?? _voiceSources[0];
        _loading = was;
    }

    private void VoiceRefresh_Click(object sender, RoutedEventArgs e) { RefreshVoiceSources(); BuildAppJson(); }
    private void VoiceSource_Opened(object? sender, EventArgs e) => RefreshVoiceSources();

    // ================================================================ live status

    private static string Mmss(double s) { if (s < 0) return "--:--"; var t = TimeSpan.FromSeconds(Math.Round(s)); return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss"); }

    private void UpdateUi()
    {
        var o = Out;
        if (o == null)
        {
            NdiStatus.Text = _engine?.Error is { Length: > 0 } ? "NDI unavailable" : "Starting…";
            NdiDot.Fill = (Brush)FindResource(_engine?.Error is { Length: > 0 } ? "Bad" : "Idle");
            ErrorText.Text = _engine?.Error ?? "";
            return;
        }
        var st = o.Status;
        // the prompter only runs in prompter mode; stop anything (remote, Companion) that starts it from the editor
        if (!_promptMode && st.AutoPlaying) o.SetAuto(false, null);
        SpeedSlider.IsEnabled = _promptMode;
        PlayBtn.Content = "▶  Prompt  (F9)";
        PlayBtn.ToolTip = "Prompter mode (F9): the prompter runs there; Esc comes back to the editor";
        if (_promptMode)
        {
            double pmWpm = st.ContentHeight > 0 && st.Words > 0 ? st.AutoSpeed / (st.ContentHeight / st.Words) * 60 : 0;
            PmState.Text = st.CountdownLeft > 0 ? $"● {st.CountdownLeft}…"
                         : (st.AutoPlaying ? (st.AutoSpeed < 0 ? "◀◀ " : "▶ ") : "❚❚ ") + $"{Math.Abs(st.AutoSpeed):0} px/s" + (pmWpm > 0 ? $", ~{pmWpm:0} wpm" : "");
            PmElapsed.Text = Mmss(st.Elapsed); PmRemain.Text = Mmss(st.Remaining);
            int step = st.AutoPlaying ? StepOf(st.AutoSpeed) : 0;
            PmStep.Text = step < 0 ? $"◀{-step}" : step.ToString();
            if (!PmSize.IsMouseCaptureWithin && Math.Abs(PmSize.Value - st.FontSize) > 0.5) { _pmSyncing = true; PmSize.Value = st.FontSize; _pmSyncing = false; }
            PmSection.Text = st.SlideCount > 0 ? (st.Slide > 0 ? $"{st.Slide}/{st.SlideCount}, {st.Section}" : "Intro") : "";
            PmVoice.Text = _s.VoiceFollowEnabled && _engine?.Voice != null ? "🎙 " + _engine.Voice.Status : "";
            ShowEditPanel(PmEditOn.IsChecked == true && !st.AutoPlaying, st.Paragraph);
            LayoutEditOverlay();   // fits itself once the picture is up, and follows size/style changes
        }
        ElapsedVal.Text = Mmss(st.Elapsed);
        RemainVal.Text = Mmss(st.Remaining);
        SectionVal.Text = st.SlideCount > 0 ? (st.Slide > 0 ? $"{st.Slide}/{st.SlideCount}, {st.Section}" : $"Intro, {st.SlideCount} sections") : "No sections";

        _syncingSliders = true;
        if (!SpeedSlider.IsMouseCaptureWithin && Math.Abs(SpeedSlider.Value - st.AutoSpeed) > 0.5) SpeedSlider.Value = st.AutoSpeed;
        if (!SizeSlider.IsMouseCaptureWithin && Math.Abs(SizeSlider.Value - st.FontSize) > 0.5) SizeSlider.Value = st.FontSize;
        _syncingSliders = false;
        double wpm = st.ContentHeight > 0 && st.Words > 0 ? st.AutoSpeed / (st.ContentHeight / st.Words) * 60 : 0;
        SpeedVal.Text = $"{st.AutoSpeed:0} px/s" + (wpm > 0 ? $", ~{wpm:0} wpm" : "");

        int pr = o.PrompterConnections, dr = o.DsmConnections;
        PrompterRx.Text = !o.HasPrompter ? "off" : pr > 0 ? $"● {pr} rx" : "live";
        DsmRx.Text = !o.HasDsm ? "off" : dr > 0 ? $"● {dr} rx" : "live";
        int feeds = (o.HasPrompter ? 1 : 0) + (o.HasDsm ? 1 : 0);
        NdiStatus.Text = $"{feeds} feed{(feeds == 1 ? "" : "s")} live, {pr + dr} receiver{(pr + dr == 1 ? "" : "s")}"
                         + (_engine?.Remote != null ? $", remote {_engine.Remote.ClientCount}" : "");
        NdiDot.Fill = (Brush)FindResource(feeds > 0 ? "Live" : "Idle");
        ErrorText.Text = _engine?.Error ?? "";

        var v = _engine?.Voice;
        if (v != null && _s.VoiceFollowEnabled)
        {
            VoiceLine.Visibility = Visibility.Visible;
            VoiceLine.Text = "🎙 " + v.Status;
            VoiceStatus.Text = v.Status;
            VoiceMeter.Value = Math.Clamp((v.LevelDb + 60) / 60, 0, 1);
        }
        else { VoiceLine.Visibility = Visibility.Collapsed; VoiceStatus.Text = string.IsNullOrEmpty(_s.VoiceSource) ? "Choose an audio source" : "Off"; VoiceMeter.Value = 0; }
        if (Tabs.SelectedIndex == 3 && (DateTime.UtcNow - _lastVoiceScan).TotalSeconds > 5 && !VoiceSource.IsDropDownOpen) RefreshVoiceSources();

        // keep the editor showing the paragraph that's on the reading line
        if (EditorFollows.IsChecked == true && !Editor.IsKeyboardFocusWithin && st.Paragraph != _lastFollowPara && !_scriptTimer.IsEnabled)
        {
            _lastFollowPara = st.Paragraph;
            var flat = ScriptIO.Flat(Editor.Document);
            if (st.Paragraph >= 0 && st.Paragraph < flat.Count)
            {
                var rect = flat[st.Paragraph].ContentStart.GetCharacterRect(LogicalDirection.Forward);
                double target = Editor.VerticalOffset + rect.Top - Editor.ViewportHeight * 0.3;
                Editor.ScrollToVerticalOffset(Math.Max(0, target));
            }
        }

        BuildStatusJson(o, pr, dr);
    }

    // ================================================================ web remote

    private string RemoteLink => $"http://{(RemoteIp.SelectedItem as string) ?? "localhost"}:{_s.RemotePort}/";

    private void UpdateRemoteLink()
    {
        bool was = _loading; _loading = true;
        var keep = RemoteIp.SelectedItem as string;
        var ips = RemoteServer.LocalIps();
        RemoteIp.ItemsSource = ips;
        RemoteIp.SelectedItem = keep != null && ips.Contains(keep) ? keep : ips.FirstOrDefault();
        _loading = was;
        ShowLink();
    }

    private void ShowLink()
    {
        bool on = _engine?.Remote != null;
        RemoteUrl.Text = on ? RemoteLink : "Web remote is off (port busy?)";
        QrImage.Source = null;
        if (!on) return;
        using var gen = new QRCoder.QRCodeGenerator();
        using var data = gen.CreateQrCode(RemoteLink, QRCoder.QRCodeGenerator.ECCLevel.M);
        var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
        var bmp = new BitmapImage();
        bmp.BeginInit(); bmp.StreamSource = new MemoryStream(png); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.EndInit();
        QrImage.Source = bmp;
    }

    private void RemoteIp_Changed(object sender, SelectionChangedEventArgs e) { if (!_loading) ShowLink(); }
    private void CopyLink_Click(object sender, RoutedEventArgs e) { try { Clipboard.SetText(RemoteLink); } catch { } }
    private void OpenLink_Click(object sender, RoutedEventArgs e) { try { Process.Start(new ProcessStartInfo(RemoteLink) { UseShellExecute = true }); } catch { } }

    private void BuildAppJson()
    {
        SyncFromOutput();
        _appJson = JsonSerializer.Serialize(new
        {
            t = "app",
            settings = _s,
            fonts = _fonts,
            fps = Settings.FpsOptions,
            resolutions = Settings.ResOptions,
            voiceSources = _voiceSources.Select(d => new { id = d.Id, name = d.Name }),
        }, JsonOpts);
        Interlocked.Increment(ref _appVersion);
    }

    private void BuildStatusJson(PromptOutput o, int pr, int dr)
    {
        var errors = new List<string>();
        if (!string.IsNullOrEmpty(_engine?.Error)) errors.Add(_engine!.Error);
        _statusJson = JsonSerializer.Serialize(new
        {
            t = "appStatus",
            file = (_modified ? "● " : "") + (_path != null ? Path.GetFileName(_path) : "Untitled script"),
            outputs = new object[]
            {
                new { name = _s.PrompterName, kind = "Prompter", on = o.HasPrompter, rx = pr },
                new { name = _s.DsmName, kind = "DSM", on = o.HasDsm, rx = dr },
            },
            voice = _s.VoiceFollowEnabled ? _engine?.Voice?.Status ?? "" : "off",
            level = _engine?.Voice?.LevelDb ?? -90,
            errors,
        }, JsonOpts);
    }

    private static readonly HashSet<string> RestartKeys = new(StringComparer.OrdinalIgnoreCase)
    { "PrompterEnabled", "PrompterName", "DsmEnabled", "DsmName", "OutputWidth", "OutputHeight", "Fps", "RemotePort" };

    public void SetValues(JsonElement values, bool restart)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            SyncFromOutput();
            bool style = false, prompter = false, voice = false;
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
                    if (prop.Name.StartsWith("Voice")) voice = true;
                    else if (prop.Name.StartsWith("PrompterFlip") || prop.Name == "PrompterSideMargin") prompter = true;
                    else if (!RestartKeys.Contains(prop.Name)) style = true;
                }
                catch { }
            }
            LoadUi();
            if (style) Out?.ApplyStyle(_s);
            if (prompter) Out?.SetPrompter(_s.PrompterFlipH, _s.PrompterFlipV, _s.PrompterSideMargin);
            if (voice) { if (values.EnumerateObject().Any(p => p.Name == "VoiceSource")) RefreshVoiceSources(); _engine?.Voice?.Configure(_s); }
            _s.Save();
            BuildAppJson();
            if (restart) await RestartOutputs();
        });
    }

    // ================================================================ close / chrome

    private bool _closing;
    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing) return;
        if (_modified)
        {
            var r = MessageBox.Show(this, "Save changes to the current script before closing?", "Prompt+", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel || (r == MessageBoxResult.Yes && !SaveScript(false))) { e.Cancel = true; return; }
            if (r == MessageBoxResult.No) DeleteAutosave();
        }
        e.Cancel = true;
        _closing = true;
        _uiTimer.Stop(); _autosave.Stop();
        SyncFromOutput();
        _s.Save();
        var eng = _engine; _engine = null;
        if (eng != null) { try { await Task.Run(async () => await eng.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(4)); } catch { } }
        Application.Current.Shutdown();
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private void UseDarkTitleBar()
    {
        var h = new WindowInteropHelper(this).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
        int caption = 0x00110E0E;
        DwmSetWindowAttribute(h, 35, ref caption, 4);
    }
}
