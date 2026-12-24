using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ProductionPlus;

/// <summary>Launcher for the Production+ suite: open or switch to PPT+, Placeholder+, Prompt+, Timer+, Interpret+ and Captions+.</summary>
public partial class MainWindow : Window     // tabs: MainWindow.Tabs.cs
{
    private sealed class Row
    {
        public required AppInfo App; public required Brush Accent, OnAccent; public required Image Logo; public required WrapPanel Feeds;
        public required Button Go, Close; public required Border Back; public string Shown = "";
    }
    private readonly List<Row> _rows = new();

    // feeds and receiver counts come from this PC's agent, which already reads them for Sentry+
    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromMilliseconds(800) };
    private AgentState? _state;
    private bool _reading;

    private async Task ReadAgent()
    {
        if (_reading) return;
        _reading = true;
        try { _state = System.Text.Json.JsonSerializer.Deserialize<AgentState>(await Http.GetStringAsync($"http://127.0.0.1:{Agent.Port}/api/agent"), Agent.Json); }
        catch { _state = null; }       // no agent: the rows still say what is running
        finally { _reading = false; }
        Refresh();
    }
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow()
    {
        InitializeComponent();
        foreach (var a in Suite.Apps) _rows.Add(BuildRow(a));
        SentryHelp.Child = HowItWorks("sentry", "Sentry+");
        SuiteHelp.Child = HowItWorks("suite", "Production+");
        VersionText.Text = "Version " + Updater.Current.ToString(3);
        Loaded += async (_, _) => await CheckForUpdate(quiet: true);
        _timer.Tick += async (_, _) => { if (WindowState != WindowState.Minimized) await ReadAgent(); };
        _ = ReadAgent();
        _timer.Start();
        Refresh();
        if (Environment.GetCommandLineArgs().Contains("--background")) { ShowActivated = false; WindowState = WindowState.Minimized; }
        if (Environment.GetCommandLineArgs().Contains("--noactivate")) ShowActivated = false;
    }

    private static Brush Hex(string h) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h)); b.Freeze(); return b; }

    private Row BuildRow(AppInfo a)
    {
        var accent = Hex(a.Accent);
        Brush on = a.Accent == "#3B5BFF" ? Brushes.White : Hex("#0E0E11");
        var logo = new Image { Width = 62, Height = 62, Margin = new Thickness(0, 0, 22, 0), Source = new BitmapImage(new Uri($"pack://application:,,,/Assets/{a.Logo}")) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);

        var name = new TextBlock { Text = a.Name, Style = (Style)FindResource("H1"), FontSize = 32 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Children = { name } };
        if (a.Wip) title.Children.Add(WipBadge(new Thickness(12, 0, 0, 0)));
        var what = new StackPanel { Width = 290, VerticalAlignment = VerticalAlignment.Center, ToolTip = a.Detail,
            Children = { title, new TextBlock { Text = a.Tagline, Foreground = (Brush)FindResource("Dim"), FontSize = 13.5 } } };
        if (!a.Optional) what.Children.Add(HowItWorks(a.Id, a.Name));   // optional apps have no video yet

        var feeds = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var go = new Button { FontSize = 16, FontFamily = new FontFamily("Bahnschrift"), Height = 46, BorderBrush = accent };
        go.Click += (_, _) => Launch(a);
        var close = new Button { Content = "Close", FontSize = 15, FontFamily = new FontFamily("Bahnschrift"), Height = 46, Width = 78, Margin = new Thickness(2, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Width = 184, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), Children = { go, close } };

        var dock = new DockPanel { Margin = new Thickness(28, 0, 28, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        dock.Children.Add(buttons); dock.Children.Add(logo); dock.Children.Add(what); dock.Children.Add(feeds);
        var row = new Row { App = a, Accent = accent, OnAccent = on, Logo = logo, Feeds = feeds, Go = go, Close = close,
            Back = new Border { Margin = new Thickness(0, 0, 0, 2), Child = dock } };
        close.Click += (_, _) => { if (Equals(close.Content, "Update")) _ = InstallOptional(a); else CloseApp(row); };   // Refresh sets which it is
        if (a.Optional)
        {
            row.Back.Height = 84;   // the main rows share the height; these keep their own
            var remove = new MenuItem { Header = $"Remove {a.Name} from this PC" };
            remove.Click += (_, _) => RemoveOptional(a);
            row.Back.ContextMenu = new ContextMenu { Items = { remove } };
            row.Back.ContextMenuOpening += (_, e) => { if (!System.IO.File.Exists(a.Path)) e.Handled = true; };
            Rack2.Children.Add(row.Back);
        }
        else Rack.Children.Add(row.Back);
        return row;
    }

    /// <summary>Link that plays the app's PHIL video (Videos\<id>.mp4, part of the install) in a pop-out window.</summary>
    private TextBlock HowItWorks(string id, string name)
    {
        var link = new Hyperlink(new Run("How it works")) { ToolTip = $"Play the {name} video (under a minute, with sound)" };
        link.SetResourceReference(TextElement.ForegroundProperty, "Text");
        link.Click += (_, _) => Try(() => VideoWindow.Play(this, System.IO.Path.Combine(AppContext.BaseDirectory, "Videos", id + ".mp4"), name));
        return new TextBlock { FontSize = 13.5, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Inlines = { link } };
    }

    /// <summary>An NDI feed: a ring in the app's colour, filled with the number of receivers when there are any.</summary>
    private static FrameworkElement Socket(Row r, FeedState f)
    {
        bool live = f.Receivers > 0;
        var ring = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), BorderThickness = new Thickness(live ? 0 : 3), BorderBrush = r.Accent, Background = live ? r.Accent : Brushes.Transparent,
            Child = live ? new TextBlock { Text = f.Receivers.ToString(), FontFamily = new FontFamily("Bahnschrift"), FontWeight = FontWeights.Bold, FontSize = 15, Foreground = r.OnAccent, HorizontalAlignment = HorizontalAlignment.Center } : null };
        var name = new TextBlock { Text = f.Name, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Width = 104, Margin = new Thickness(9, 0, 8, 0) };
        return new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3), Children = { ring, name },
            ToolTip = $"{f.Name}: " + (f.Receivers == 1 ? "1 receiver" : live ? $"{f.Receivers} receivers" : "nothing is receiving it") };
    }

    /// <summary>Muted amber "work in progress" tag (Suite.Apps, Wip: true).</summary>
    public static Border WipBadge(Thickness margin) => new()
    {
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = margin, Padding = new Thickness(7, 2, 7, 2),
        Background = Hex("#33C78A1E"), BorderBrush = Hex("#99C78A1E"), BorderThickness = new Thickness(1), ToolTip = "Work in progress",
        Child = new TextBlock { Text = "WIP", FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = Hex("#C78A1E") }
    };

    private static string ExePath(AppInfo a) => a.Path;
    private static Process? Running(AppInfo a) => a.Running();

    private void Refresh()
    {
        foreach (var r in _rows)
        {
            bool installed = System.IO.File.Exists(ExePath(r.App));
            var p = Running(r.App);
            bool on = p != null;
            p?.Dispose();
            r.Back.Background = (Brush)FindResource(on ? "Card" : "Deep");
            r.Logo.Opacity = on ? 1 : 0.5;
            bool busy = _installing.TryGetValue(r.App.Id, out var progress);
            bool install = r.App.Optional && !installed && !on;
            // after Production+ updates, an optional app offers Update next to Open, so opening it never waits for a download
            bool update = !on && !busy && OptionalApps.Stale(r.App);
            r.Go.Content = busy ? progress : on ? "Show" : install ? "Install" : "Open";
            r.Go.IsEnabled = !busy && (installed || on || install);
            r.Go.Width = on || update ? 104 : 184;
            r.Go.Background = on ? r.Accent : Brushes.Transparent;      // not running: an outline
            r.Go.Foreground = on ? r.OnAccent : (Brush)FindResource("Text");
            r.Close.Visibility = on || update ? Visibility.Visible : Visibility.Collapsed;
            r.Close.Content = on ? "Close" : "Update";
            r.Close.ToolTip = on ? null : $"Download the {r.App.Name} that matches this Production+ version";

            // the sockets: redrawn only when a feed or a count changes
            var feeds = on ? _state?.Apps.FirstOrDefault(a => a.Id == r.App.Id)?.Feeds : null;
            string shown = !on ? (installed ? "Not running" : r.App.Optional ? "Not installed on this PC" : "Not installed") : feeds is { Count: > 0 } ? string.Join("|", feeds.Select(f => f.Name + f.Receivers)) : "Running";
            if (shown == r.Shown) continue;
            r.Shown = shown;
            r.Feeds.Children.Clear();
            if (on && feeds is { Count: > 0 })
                foreach (var f in feeds.Take(12)) r.Feeds.Children.Add(Socket(r, f));
            else r.Feeds.Children.Add(new TextBlock { Text = shown, FontSize = 14, Foreground = (Brush)FindResource(on ? "Text" : "Dim") });
        }
        bool ndi = NdiInstalled();
        NdiDot.Fill = (Brush)FindResource(ndi ? "Live" : "Warn");
        NdiText.Text = ndi ? "NDI Runtime installed" : "NDI Runtime not found. The apps need it to send NDI.";
        NdiLink.Visibility = ndi ? Visibility.Collapsed : Visibility.Visible;
        UpdateTabs();
    }

    private static bool NdiInstalled()
    {
        foreach (var v in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5" })
        {
            var d = Environment.GetEnvironmentVariable(v);
            if (!string.IsNullOrEmpty(d) && System.IO.File.Exists(System.IO.Path.Combine(d, "Processing.NDI.Lib.x64.dll"))) return true;
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);

    private void Launch(AppInfo a)
    {
        bool running; using (var rp = a.Running()) running = rp != null;
        if (a.Optional && !running && !System.IO.File.Exists(a.Path)) { _ = InstallOptional(a); return; }
        if (ShowInTab(a)) return;
        var p = Running(a);
        if (p != null)
        {
            var h = p.MainWindowHandle;
            if (h != IntPtr.Zero) { if (IsIconic(h)) ShowWindow(h, 9); SetForegroundWindow(h); }
            p.Dispose();
            return;
        }
        try { Process.Start(new ProcessStartInfo(ExePath(a)) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, $"Couldn't open {a.Name}:\n{ex.Message}", "Production+", MessageBoxButton.OK, MessageBoxImage.Warning); }
        Refresh();
    }

    private readonly Dictionary<string, string> _installing = new();   // app id -> progress text on its button

    private async Task InstallOptional(AppInfo a)
    {
        bool update = System.IO.File.Exists(a.Path);
        if (!update && MessageBox.Show(this, $"Install {a.Name} on this PC?\n\n{a.Detail}", "Production+", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        // like the Production+ update: progress in the footer, the button waits, and the rest of Production+ stays usable
        string doing = update ? "Updating" : "Installing";
        _installing[a.Id] = doing + "…"; Refresh();
        void Status(string s) { if (!_updating) UpdateText.Text = s; }
        try
        {
            await OptionalApps.Install(a, new Progress<double>(f => Status($"{doing} {a.Name}: downloading {f:P0}…")));
            Status($"{a.Name} {(update ? "updated" : "installed")}");
            _installing.Remove(a.Id);
            if (!update) Launch(a);
        }
        catch (Exception ex)
        {
            Status($"{a.Name} {(update ? "update" : "install")} failed");
            MessageBox.Show(this, $"Couldn't {(update ? "update" : "install")} {a.Name}:\n{ex.Message}", "Production+", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _installing.Remove(a.Id); Refresh(); }
    }

    private void RemoveOptional(AppInfo a)
    {
        using (var p = a.Running()) if (p != null) { MessageBox.Show(this, $"Close {a.Name} first.", "Production+"); return; }
        if (MessageBox.Show(this, $"Remove {a.Name} from this PC? Its settings are kept, so installing it again brings them back.", "Production+", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        Try(() => OptionalApps.Remove(a));
        Refresh();
    }

    private void CloseApp(Row r)
    {
        int rx = _state?.Apps.FirstOrDefault(a => a.Id == r.App.Id)?.Feeds?.Sum(f => f.Receivers) ?? 0;
        if (MessageBox.Show(this, $"Close {r.App.Name}? Its NDI feeds stop" + (rx > 0 ? $", and {rx} receiver{(rx == 1 ? " is" : "s are")} using them." : "."),
                            "Production+", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        using var p = Running(r.App);
        // the same as its own X, so it can still ask about unsaved work; with no window it's stuck, so end it
        if (p != null && !p.CloseMainWindow()) try { p.Kill(); } catch { }
    }

    private void ExportAll_Click(object sender, RoutedEventArgs e) => Try(() => ConfigBackup.Export(this));
    private void ImportAll_Click(object sender, RoutedEventArgs e) => Try(() => ConfigBackup.Import(this));
    private void Try(Action a) { try { a(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Production+", MessageBoxButton.OK, MessageBoxImage.Warning); } }

    private void Sentry_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--sentry") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = true });

    private void Link_Navigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    // ------------------------------------------------------------ updates from GitHub
    private Updater.Release? _latest;
    private bool _updating;

    private async Task CheckForUpdate(bool quiet)
    {
        if (_updating) return;
        UpdateBtn.IsEnabled = false;
        if (!quiet) UpdateText.Text = "Checking…";
        try
        {
            _latest = await Updater.Latest();
            if (_latest != null && Updater.IsNewer(_latest))
            {
                UpdateText.Text = $"Version {_latest.Version.ToString(3)} is available";
                UpdateText.Foreground = (Brush)FindResource("Live");
                UpdateBtn.Content = $"Update to {_latest.Version.ToString(3)}";
                UpdateBtn.Style = (Style)FindResource("AccentButton");
                UpdateBtn.ClearValue(BackgroundProperty);
                if (quiet && SkippedVersion != _latest.Tag) await ShowUpdatePopup(_latest);
            }
            else
            {
                _latest = null;
                UpdateText.Text = quiet ? "" : "Production+ is up to date";
                UpdateBtn.Content = "Check for updates";
            }
        }
        catch { if (!quiet) UpdateText.Text = "Couldn't reach GitHub to check for updates"; }
        UpdateBtn.IsEnabled = true;
    }

    private static string SkipPath => System.IO.Path.Combine(Suite.DataDir, "update-skip.txt");
    private static string? SkippedVersion { get { try { return System.IO.File.ReadAllText(SkipPath).Trim(); } catch { return null; } } }

    /// <summary>On opening Production+: what's new in the release, with Update now / Later. Nothing installs without a click.</summary>
    private async Task ShowUpdatePopup(Updater.Release rel)
    {
        string notes = await Updater.Notes(rel);
        var running = Suite.Apps.Where(a => { using var p = a.Running(); return p != null; }).Select(a => a.Name).ToList();
        var body = new StackPanel { Margin = new Thickness(26, 20, 26, 22) };
        var w = new Window { Owner = this, Title = "Update available", Width = 560, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Style = (Style)FindResource("DarkWindow"), Icon = Icon, Content = body, ShowInTaskbar = false };
        Showstream.Theming.ThemeManager.TitleBar(w);
        body.Children.Add(new TextBlock { Text = $"Production+ {rel.Version.ToString(3)} is available", FontSize = 22, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Bahnschrift") });
        body.Children.Add(new TextBlock { Text = $"You have {Updater.Current.ToString(3)}.", Foreground = (Brush)FindResource("Dim"), Margin = new Thickness(0, 4, 0, 12) });
        if (notes.Length > 0)
            body.Children.Add(new ScrollViewer { MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12),
                Content = new TextBlock { Text = notes, TextWrapping = TextWrapping.Wrap, LineHeight = 21 } });
        body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), Foreground = (Brush)FindResource(running.Count > 0 ? "Warn" : "Dim"),
            Text = running.Count > 0 ? $"Updating closes {string.Join(", ", running)}, which stops their NDI outputs. Don't update during a show." : "Your settings are kept." });
        var skip = new CheckBox { Content = $"Don't remind me about {rel.Version.ToString(3)}", Margin = new Thickness(0, 0, 0, 16) };
        body.Children.Add(skip);
        bool go = false;
        var now = new Button { Content = "Update now", Style = (Style)FindResource("AccentButton"), Padding = new Thickness(16, 6, 16, 6) };
        var later = new Button { Content = "Later", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(10, 0, 0, 0), IsDefault = true, IsCancel = true };
        now.Click += (_, _) => { go = true; w.Close(); };
        later.Click += (_, _) => w.Close();
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { now, later } });
        w.ShowDialog();
        if (skip.IsChecked == true) try { System.IO.File.WriteAllText(SkipPath, rel.Tag); } catch { }
        if (go) await Install();
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_latest == null) { await CheckForUpdate(quiet: false); return; }
        var r = MessageBox.Show(this, $"Download and install Production+ {_latest.Version.ToString(3)}?\n\nSetup closes the Production+ apps that are running (which stops their NDI outputs) and keeps your settings.",
                                "Update Production+", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (r != MessageBoxResult.OK) return;
        await Install();
    }

    private async Task Install()
    {
        if (_latest == null || _updating) return;
        _updating = true; UpdateBtn.IsEnabled = false;
        try
        {
            var file = await Updater.Download(_latest, new Progress<double>(f => UpdateText.Text = $"Downloading {f:P0}…"));
            UpdateText.Text = "Starting setup…";
            Updater.RunInstaller(file);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateText.Text = "Update failed";
            MessageBox.Show(this, "The update couldn't be installed:\n\n" + ex.Message, "Production+", MessageBoxButton.OK, MessageBoxImage.Warning);
            UpdateBtn.IsEnabled = true;
        }
        finally { _updating = false; }
    }

    private void ShowReady_Click(object sender, RoutedEventArgs e) => new ShowReadyWindow(this).Show();

    // ------------------------------------------------------------ Companion module (same as Timer+)
    private async void Companion_Click(object sender, RoutedEventArgs e)
    {
        var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "Companion");
        var tgz = System.IO.Directory.Exists(dir) ? System.IO.Directory.GetFiles(dir, CompanionLink.ModuleId + "-*.tgz").OrderBy(f => f).LastOrDefault() : null;
        if (tgz == null) { MessageBox.Show(this, "The Companion module files aren't in this install.", "Production+"); return; }
        CompanionBtn.IsEnabled = false;
        try
        {
            await using var link = await CompanionLink.ConnectAsync(CompanionLink.FindPort());
            bool live = await link.InstallModule(await System.IO.File.ReadAllBytesAsync(tgz));   // a version Companion already has is answered "already exists": fine
            int moved = live ? await link.UseNewestModule() : 0;
            MessageBox.Show(this, live
                ? "The Production+ module is installed. In Companion add the connection Showstream: Production+ (or use Timer+ to add the Timer+ page)."
                  + (moved > 0 ? $"\n\n{moved} existing Production+ connection(s) moved to the newest module version, and older versions removed." : "")
                : "The module is installed in Companion's modules folder.\n\nRestart Companion (quit it from the tray icon and open it again) so it loads Showstream: Production+.",
                "Production+", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't install the module:\n\n" + ex.Message, "Production+", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { CompanionBtn.IsEnabled = true; }
    }
}
