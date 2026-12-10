using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProductionPlus;

/// <summary>Sentry+'s recorder: which vMix PCs, which mode, and the start times (from the client's agenda or added by hand).</summary>
public sealed class RecorderWindow : Window
{
    private readonly RecorderConfig _cfg = RecorderConfig.Load();
    private readonly StackPanel _status = new(), _targets = new(), _starts = new(), _found = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private List<Agenda.Line> _lines = new();
    private readonly DatePicker _showDay = new() { SelectedDate = DateTime.Today, Width = 140 };
    private readonly TextBox _lead, _paste;
    private List<VmixFinder.Found> _vmix = new();
    private readonly TextBlock _scan = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
    private readonly StackPanel _usual = new();
    private bool _scanning;

    /// <summary>Grey example text in an empty box, gone as soon as there is text.</summary>
    private static Grid Hinted(Control box, string hint)
    {
        var h = new TextBlock { Text = hint, IsHitTestVisible = false, Opacity = 0.42, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = hint.Contains('\n') ? VerticalAlignment.Top : VerticalAlignment.Center, FontStyle = FontStyles.Italic };
        if (hint.Contains('\n')) h.Margin = new Thickness(8, 6, 0, 0);
        string Text() => box is TextBox t ? t.Text : ((ComboBox)box).Text;
        void Update() => h.Visibility = string.IsNullOrEmpty(Text()) ? Visibility.Visible : Visibility.Collapsed;
        box.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Update()));
        if (box is ComboBox cb) cb.SelectionChanged += (_, _) => box.Dispatcher.BeginInvoke(Update);
        box.Loaded += (_, _) => Update();
        return new Grid { Children = { box, h }, HorizontalAlignment = HorizontalAlignment.Left };
    }

    private Brush Res(string key) => (Brush)FindResource(key);
    private TextBlock Section(string t) => new() { Text = t, Style = (Style)FindResource("Section"), Margin = new Thickness(0, 22, 0, 6) };
    private TextBlock Hint(string t) => new() { Text = t, Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private static Button Btn(string t, Action a, string? tip = null) { var b = new Button { Content = t, ToolTip = tip, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }; b.Click += (_, _) => a(); return b; }
    private static StackPanel Row(params UIElement[] e) { var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) }; foreach (var x in e) p.Children.Add(x); return p; }

    public RecorderWindow(Window owner)
    {
        Owner = owner; Title = "Sentry+ recorder"; Width = 860; Height = 860; MinWidth = 640;
        Style = (Style)FindResource("DarkWindow"); WindowStartupLocation = WindowStartupLocation.CenterOwner; Icon = owner.Icon;
        Showstream.Theming.ThemeManager.TitleBar(this);
        var body = new StackPanel { Margin = new Thickness(26, 18, 26, 26) };
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        body.Children.Add(new TextBlock { Text = "Recorder", FontSize = 24, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Bahnschrift") });
        body.Children.Add(Hint($"A safety net for forgetting to record. At each start time it checks every vMix PC below for 15 minutes and presses Start "
            + "if it isn't recording. It never stops a recording: stop for breaks yourself as usual, and the next start time catches you if you forget to start again. "
            + $"It runs on this PC ({Environment.MachineName}) in the Production+ agent, so it keeps working with Sentry+ closed. Keep this PC on."));
        var armed = new CheckBox { Content = "Armed", IsChecked = _cfg.Armed, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 8) };
        armed.Click += (_, _) => { _cfg.Armed = armed.IsChecked == true; Save(); };
        body.Children.Add(armed);
        _lead = new TextBox { Width = 50, Text = _cfg.LeadMinutes.ToString(), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "0 to 120 minutes" };
        void Lead()
        {
            if (int.TryParse(_lead.Text.Trim(), out int n) && n is >= 0 and <= 120) { _lead.ClearValue(BorderBrushProperty); if (n != _cfg.LeadMinutes) { _cfg.LeadMinutes = n; Save(); ShowStarts(); ShowFound(); } }
            else { _lead.Text = _cfg.LeadMinutes.ToString(); }
        }
        _lead.LostFocus += (_, _) => Lead();
        _lead.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Lead(); };
        body.Children.Add(Row(new TextBlock { Text = "Start recording", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, _lead,
            new TextBlock { Text = "minutes before each agenda time (times you add by hand are exact)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) }));
        body.Children.Add(new Border { Height = 8 });
        body.Children.Add(_status);

        body.Children.Add(Section("vMix PCs"));
        body.Children.Add(Hint("The main vMix PC and the gatekeeper that streams. Address: its IP, plus :port if vMix's Web Controller isn't on 8088. "
            + "Record is vMix's main recording, MultiCorder its per-input recorder; tick both to make sure of both."));
        body.Children.Add(Row(_scan, Btn("Search again", () => _ = Scan(), "Look for vMix on this network again")));
        body.Children.Add(_usual);
        body.Children.Add(_targets);
        body.Children.Add(Row(Btn("Add vMix PC", () => { _cfg.Targets.Add(new RecorderTarget { Name = _cfg.Targets.Count == 0 ? "Main vMix" : _cfg.Targets.Count == 1 ? "Gatekeeper" : "" }); Save(); ShowTargets(); })));

        body.Children.Add(Section("Start times"));
        body.Children.Add(Hint("When recording must be running. Agenda times record the lead time early; changing the minutes above moves them all. Past ones stay listed (dimmed)."));
        body.Children.Add(_starts);
        var day = new DatePicker { SelectedDate = DateTime.Today, Width = 140, VerticalAlignment = VerticalAlignment.Center };
        var next = DateTime.Now.AddMinutes(15 - DateTime.Now.Minute % 15);
        var time = new TimeBox { Value = new TimeSpan(next.Hour, next.Minute, 0) };
        var label = new TextBox { Width = 300, ToolTip = "What it's for (optional)", VerticalContentAlignment = VerticalAlignment.Center };
        body.Children.Add(Row(new TextBlock { Text = "Record from (exact)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, day, Gap(), Gap(), time));
        body.Children.Add(Row(new Border { Width = 128 }, Hinted(label, "What it's for, e.g. Doors open, day 2"),
            Btn("Add", () =>
            {
                AddStart((day.SelectedDate ?? DateTime.Today).Date + time.Value, label.Text.Trim().Length > 0 ? label.Text.Trim() : "Added by hand", exact: true); label.Clear();
            })));

        int agenda = body.Children.Count;
        body.Children.Add(Section("From the client's agenda"));
        body.Children.Add(Hint("Open the client's run of show (Word, Excel or CSV), or paste its text (from a PDF or email). It suggests a start for the first item "
            + "of each day and the first item after each break; recording starts the lead time set at the top before each. Untick anything that isn't right before adding."));
        _showDay.SelectedDateChanged += (_, _) => Find();
        body.Children.Add(Row(new TextBlock { Text = "First show day", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, _showDay));
        _paste = new TextBox { AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap, Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 6), FontFamily = new FontFamily("Consolas") };
        body.Children.Add(Hinted(_paste, "Paste the agenda here, for example:\n9:00 AM   Welcome and opening remarks\n10:30 AM  Coffee break\n10:45 AM  Panel: the year ahead\n12:00 PM  Lunch\n1:00 PM   Afternoon keynote"));
        _paste.Width = 780;
        body.Children.Add(Row(Btn("Open file…", Open), Btn("Find times in the text", Find), Btn("Add ticked start times", AddTicked)));
        body.Children.Add(_found);
        for (int i = agenda; i < body.Children.Count; i++) Showstream.Theming.Mode.SetAdvanced(body.Children[i], true);

        ShowTargets(); ShowStarts();
        _ = Scan();
        _timer.Tick += async (_, _) => await Poll();
        _timer.Start(); _ = Poll();
        Closed += (_, _) => _timer.Stop();
    }

    private static FrameworkElement Gap() => new Border { Width = 6 };

    private void Save()
    {
        try { _cfg.Save(); }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't save the recorder schedule: " + ex.Message, "Sentry+", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }


    // ------------------------------------------------------------ vMix PCs
    private async Task Scan()
    {
        if (_scanning) return;
        _scanning = true; _scan.Text = "Looking for vMix on this network…"; _scan.Foreground = Res("Dim");
        try
        {
            var known = new List<string>();
            try { var f = System.IO.Path.Combine(Suite.DataDir, "sentry.json"); if (System.IO.File.Exists(f)) known = (JsonSerializer.Deserialize<SentryConfig>(System.IO.File.ReadAllText(f))?.Pcs ?? new()).Select(p => p.Ip).ToList(); } catch { }
            _vmix = await VmixFinder.Find(known);
            _scan.Text = _vmix.Count == 0 ? "No vMix found on this network. Check vMix's Web Controller is on (Settings, Web Controller), or type the IP."
                : $"Found vMix on {_vmix.Count} PC{(_vmix.Count == 1 ? "" : "s")}: pick one from the list in each row.";
            _scan.Foreground = Res(_vmix.Count == 0 ? "Warn" : "Live");
        }
        catch (Exception ex) { _scan.Text = "Couldn't search the network: " + ex.Message; }
        finally { _scanning = false; }
        if (!_targets.IsKeyboardFocusWithin) ShowTargets(); // rebuilding would wipe what's being typed; the lists refill on opening anyway
    }

    private void ShowTargets()
    {
        _targets.Children.Clear();
        _usual.Children.Clear();
        if (_cfg.Targets.Count == 0)
            _usual.Children.Add(Row(Btn("Use the usual setup: Main vMix + Gatekeeper", () =>
            {
                _cfg.Targets.Add(new RecorderTarget { Name = "Main vMix", Record = true });
                _cfg.Targets.Add(new RecorderTarget { Name = "Gatekeeper", Record = true });
                Save(); ShowTargets();
            }, "Adds both rows with Record ticked; then pick each PC from the list")));
        foreach (var t in _cfg.Targets)
        {
            var name = new TextBox { Text = t.Name, Width = 150, ToolTip = "Name", VerticalContentAlignment = VerticalAlignment.Center };
            var host = new ComboBox { IsEditable = true, Width = 330, ToolTip = "Pick a vMix found on the network, or type its IP (add :port if not 8088)", VerticalContentAlignment = VerticalAlignment.Center };
            foreach (var v in _vmix) host.Items.Add(v.Display);
            host.Text = _vmix.FirstOrDefault(v => v.Host == t.Host)?.Display ?? t.Host;
            host.DropDownOpened += (_, _) =>
            {
                string typed = host.Text; host.Items.Clear(); foreach (var v in _vmix) host.Items.Add(v.Display); host.Text = typed;
            };
            host.SelectionChanged += (_, _) =>
            {
                if (host.SelectedIndex < 0) return;
                var v = _vmix[host.SelectedIndex];
                if (name.Text.Trim().Length == 0) name.Text = v.Name;
                t.Host = v.Host; t.Name = name.Text.Trim(); Save();
            };
            var rec = new CheckBox { Content = "Record", IsChecked = t.Record, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
            var mc = new CheckBox { Content = "MultiCorder", IsChecked = t.MultiCorder, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            void Keep()
            {
                string h = host.Text.Trim();
                t.Name = name.Text.Trim(); t.Host = _vmix.FirstOrDefault(v => v.Display == h)?.Host ?? h; t.Record = rec.IsChecked == true; t.MultiCorder = mc.IsChecked == true; Save();
            }
            name.LostFocus += (_, _) => Keep(); host.LostFocus += (_, _) => Keep(); rec.Click += (_, _) => Keep(); mc.Click += (_, _) => Keep();
            _targets.Children.Add(Row(Hinted(name, "e.g. Main vMix"), Gap(), Hinted(host, "Pick a vMix PC, or type its IP"), rec, mc, Btn("Remove", () => { _cfg.Targets.Remove(t); Save(); ShowTargets(); })));
        }
        if (_cfg.Targets.Count == 0) _targets.Children.Add(Hint("No vMix PCs yet."));
    }

    // ------------------------------------------------------------ start times
    private void AddStart(DateTime at, string label, bool exact)
    {
        if (_cfg.Starts.Any(s => s.At == at && s.Exact == exact)) return;
        _cfg.Starts.Add(new RecorderStart { At = at, Label = label, Exact = exact });
        _cfg.Starts.Sort((a, b) => a.At.CompareTo(b.At));
        Save(); ShowStarts();
    }

    private RecorderStart? _editing;

    /// <summary>A hand-set time opened for editing: day, time and label, saved in place.</summary>
    private Border Editor(RecorderStart s)
    {
        var day = new DatePicker { SelectedDate = s.At.Date, Width = 140, VerticalAlignment = VerticalAlignment.Center };
        var time = new TimeBox { Value = s.At.TimeOfDay };
        var label = new TextBox { Text = s.Label, Width = 300, VerticalContentAlignment = VerticalAlignment.Center };
        var box = new StackPanel();
        box.Children.Add(Row(day, Gap(), Gap(), time));
        box.Children.Add(Row(label, Btn("Save", () =>
        {
            s.At = (day.SelectedDate ?? s.At).Date + time.Value;
            if (label.Text.Trim().Length > 0) s.Label = label.Text.Trim();
            _editing = null; _cfg.Starts.Sort((a, b) => a.At.CompareTo(b.At)); Save(); ShowStarts();
        }), Btn("Cancel", () => { _editing = null; ShowStarts(); })));
        return new Border { Child = box, BorderBrush = Res("Accent"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 4, 0, 4) };
    }

    private void ShowStarts()
    {
        _starts.Children.Clear();
        var now = DateTime.Now;
        int lead = _cfg.LeadMinutes;
        foreach (var s in _cfg.Starts.OrderBy(s => s.RecordAt(lead)))
        {
            bool past = s.RecordAt(lead) + Recorder.Window < now;
            var when = new TextBlock { Text = s.RecordAt(lead).ToString("ddd MMM d   h:mm tt"), Width = 190, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var what = new TextBlock { Text = (s.Exact ? "" : $"{s.At:h:mm tt} on the agenda: ") + s.Label, Width = 380, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = s.Label, VerticalAlignment = VerticalAlignment.Center };
            if (s == _editing) { _starts.Children.Add(Editor(s)); continue; }
            var row = Row(when, what);
            if (s.Exact) row.Children.Add(Btn("Edit", () => { _editing = s; ShowStarts(); }, "Change this time or its label"));
            row.Children.Add(Btn("Remove", () => { _cfg.Starts.Remove(s); Save(); ShowStarts(); }));
            if (past) row.Opacity = 0.45;
            _starts.Children.Add(row);
        }
        if (_cfg.Starts.Count == 0) _starts.Children.Add(Hint("No start times yet."));
        else if (_cfg.Starts.Any(s => s.RecordAt(lead) + Recorder.Window < now))
            _starts.Children.Add(Row(Btn("Remove past times", () => { _cfg.Starts.RemoveAll(s => s.RecordAt(_cfg.LeadMinutes) + Recorder.Window < DateTime.Now); Save(); ShowStarts(); })));
    }

    // ------------------------------------------------------------ agenda
    private void Open()
    {
        var d = new Microsoft.Win32.OpenFileDialog { Filter = "Run of show (Word, Excel, CSV, text)|*.docx;*.xlsx;*.csv;*.tsv;*.txt|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        try { _paste.Text = Agenda.ReadText(d.FileName).Replace("\r", ""); Find(); }
        catch (Exception ex) { MessageBox.Show(this, ex is NotSupportedException ? ex.Message : "Couldn't read that file: " + ex.Message, "Sentry+", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void Find() { _lines = Agenda.Parse(_paste.Text.Replace("\r", ""), _showDay.SelectedDate ?? DateTime.Today); ShowFound(); }

    private void ShowFound()
    {
        _found.Children.Clear();
        if (_paste.Text.Trim().Length > 0 && _lines.Count == 0) _found.Children.Add(Hint("No times found in that text."));
        for (int i = 0; i < _lines.Count; i++)
        {
            var l = _lines[i]; int k = i;
            var at = l.At.AddMinutes(-_cfg.LeadMinutes);
            var box = new CheckBox { IsChecked = l.Pick, Margin = new Thickness(0, 2, 0, 2), Opacity = l.Kind == "show" ? 1 : 0.55,
                Content = $"{l.At:ddd MMM d   h:mm tt}   {l.Label}" + (l.Kind == "break" ? "   (break)" : l.Kind == "crew" ? "   (crew, not show)" : "") + (l.Pick ? $"   → record from {at:h:mm tt}" : "") };
            box.Click += (_, _) => { _lines[k] = _lines[k] with { Pick = box.IsChecked == true }; ShowFound(); };
            _found.Children.Add(box);
        }
    }

    private void AddTicked()
    {
        foreach (var l in _lines.Where(l => l.Pick)) AddStart(l.At, l.Label, exact: false);
        _found.Children.Insert(0, Hint($"Added {_lines.Count(l => l.Pick)} start time(s) to the list above."));
    }

    // ------------------------------------------------------------ live status, from this PC's agent
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public static async Task<RecorderState?> Fetch()
    {
        try { return JsonSerializer.Deserialize<RecorderState>(await Http.GetStringAsync($"http://127.0.0.1:{Agent.Port}/api/agent/recorder"), Agent.Json); }
        catch { return null; }
    }

    /// <summary>One line for Sentry+'s header button.</summary>
    public static string Summary(RecorderState? s)
    {
        if (s == null) return "Recorder: agent not answering";
        if (!s.Armed || s.Targets.Count == 0) return "Recorder: off";
        if (s.Targets.Any(t => t.Missing || !t.Reachable && s.Active != null)) return "Recorder: ⚠ NOT RECORDING";
        int on = s.Targets.Count(t => t.Reachable && (!t.Record || t.Recording) && (!t.MultiCorder || t.MultiCording));
        return on > 0 ? $"Recorder: ● {on}/{s.Targets.Count} recording" : s.Next is { } n ? $"Recorder: next {n.At:h:mm tt}" : "Recorder: armed";
    }

    private async Task Poll()
    {
        var s = await Fetch();
        _status.Children.Clear();
        if (s == null) { _status.Children.Add(new TextBlock { Text = "This PC's Production+ agent isn't answering, so nothing is being watched. Open Production+ on this PC (it starts the agent).", Foreground = Res("Bad"), TextWrapping = TextWrapping.Wrap }); return; }
        foreach (var t in s.Targets)
        {
            string text = !t.Reachable ? t.Note
                : string.Join(", ", new[] { t.Record ? (t.Recording ? "● Recording" : "Record off") : null, t.MultiCorder ? (t.MultiCording ? "● MultiCorder" : "MultiCorder off") : null }.Where(x => x != null));
            var brush = !t.Reachable || t.Missing ? Res("Bad") : (t.Record && t.Recording) || (t.MultiCorder && t.MultiCording) ? Res("Live") : Res("Dim");
            _status.Children.Add(new TextBlock { Text = $"{t.Name}:  {text}" + (t.Missing ? "  (should be recording)" : ""), Foreground = brush, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 1, 0, 1) });
        }
        string when = s.Active is { } a ? $"Making sure of recording for “{a.Label}” until {(a.At + Recorder.Window):h:mm tt}."
            : s.Next is { } n ? $"Next start: {n.At:ddd h:mm tt}, {n.Label}." : "No start times ahead.";
        _status.Children.Add(new TextBlock { Text = s.Armed ? when : "Not armed: nothing will be pressed.", Foreground = Res("Dim"), Margin = new Thickness(0, 4, 0, 0) });
    }
}
