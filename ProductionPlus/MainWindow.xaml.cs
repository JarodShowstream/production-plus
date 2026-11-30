using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ProductionPlus;

/// <summary>Launcher for the Production+ suite: open or switch to PPT+, Placeholder+, Prompt+, Timer+, Interpret+ and Captions+.</summary>
public partial class MainWindow : Window
{
    private sealed record AppInfo(string Name, string Exe, string Logo, string Accent, string Tagline, string Detail);

    private static readonly AppInfo[] Apps =
    {
        new("PPT+", "PptNdi.exe", "pptplus_256.png", "#F2306F", "PowerPoint presenter view over NDI",
            "Current slide (with audio), next slide, speaker notes and a mirrored teleprompter feed, plus a web remote."),
        new("Placeholder+", "PlaceholderPlus.exe", "placeholderplus_256.png", "#3B5BFF", "Camera placeholders & test signal",
            "CAM 1–12 stand-in feeds and colour bars with line-up tone, at almost no network bandwidth."),
        new("Prompt+", "PromptPlus.exe", "promptplus_256.png", "#13B57A", "Script prompter with voice follow",
            "Write or import scripts, prompt with mirror and DSM feeds, and let offline Whisper follow the presenter."),
        new("Timer+", "TimerPlus.exe", "timerplus_256.png", "#FF8A1F", "NDI timers & clocks for overlays",
            "Countdown that runs into +over time, with transparent feeds, colour warnings and Companion control."),
        new("Interpret+", "InterpretPlus.exe", "interpretplus_256.png", "#9B6BFF", "English ⇄ French interpretation",
            "Live EN/FR interpreter channels for Zoom: passthrough plus spoken translation, transcript and solo bus."),
        new("Captions+", "CaptionsPlus.exe", "captionsplus_256.png", "#14B4E6", "Live captions over NDI",
            "Automatic, confirmed-word captions from your mixer: speaker names and colours, roll-up or pop-on, transparent feed."),
    };

    private sealed class Card { public required AppInfo App; public required Ellipse Dot; public required TextBlock State; public required Button Go; }
    private readonly List<Card> _cards = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow()
    {
        InitializeComponent();
        foreach (var a in Apps) _cards.Add(BuildCard(a));
        VersionText.Text = "Version " + Updater.Current.ToString(3) + " · Showstream";
        Loaded += async (_, _) => await CheckForUpdate(quiet: true);
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
        SourceInitialized += (_, _) => DarkTitleBar();
        if (Environment.GetCommandLineArgs().Contains("--background")) { ShowActivated = false; WindowState = WindowState.Minimized; }
        if (Environment.GetCommandLineArgs().Contains("--noactivate")) ShowActivated = false;
    }

    private static Brush Hex(string h) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h)); b.Freeze(); return b; }

    private Card BuildCard(AppInfo a)
    {
        var accent = Hex(a.Accent);
        var logo = new Image { Width = 64, Height = 64, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12),
            Source = new BitmapImage(new Uri($"pack://application:,,,/Assets/{a.Logo}")) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        var name = new TextBlock { Text = a.Name, FontSize = 23, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Bahnschrift") };
        var tag = new TextBlock { Text = a.Tagline, Foreground = accent, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 10) };
        var detail = new TextBlock { Text = a.Detail, Style = (Style)FindResource("Hint"), FontSize = 12.5, LineHeight = 18 };
        var dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 8, 0), Fill = (Brush)FindResource("Idle") };
        var state = new TextBlock { Foreground = (Brush)FindResource("Dim") };
        var status = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        status.Children.Add(dot); status.Children.Add(state);
        var go = new Button { Content = "Open", Padding = new Thickness(0, 10, 0, 10), FontSize = 14, FontWeight = FontWeights.SemiBold,
            Style = (Style)FindResource("AccentButton"), Background = accent, BorderBrush = accent };
        go.Click += (_, _) => Launch(a);

        var bottom = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        bottom.Children.Add(status); bottom.Children.Add(go);
        var top = new StackPanel();
        top.Children.Add(logo); top.Children.Add(name); top.Children.Add(tag); top.Children.Add(detail);
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(top);
        Grid.SetRow(bottom, 1); grid.Children.Add(bottom);

        var card = new Border { Style = (Style)FindResource("CardStyle"), Padding = new Thickness(20), Margin = new Thickness(6, 0, 6, 12), Child = grid };
        // thin accent line along the top of each card
        var wrap = new Grid();
        wrap.Children.Add(card);
        wrap.Children.Add(new Border { Height = 3, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(18, 0, 18, 0), CornerRadius = new CornerRadius(2), Background = accent });
        Cards.Children.Add(wrap);
        return new Card { App = a, Dot = dot, State = state, Go = go };
    }

    private static string ExePath(AppInfo a) => System.IO.Path.Combine(AppContext.BaseDirectory, a.Exe);

    private static Process? Running(AppInfo a) =>
        Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(a.Exe)).FirstOrDefault();

    private void Refresh()
    {
        foreach (var c in _cards)
        {
            bool installed = System.IO.File.Exists(ExePath(c.App));
            var p = Running(c.App);
            c.Dot.Fill = (Brush)FindResource(p != null ? "Live" : installed ? "Idle" : "Bad");
            c.State.Text = p != null ? "Running" : installed ? "Not running" : "Not installed";
            c.Go.Content = p != null ? "Show window" : "Open";
            c.Go.IsEnabled = installed || p != null;
            p?.Dispose();
        }
        bool ndi = NdiInstalled();
        NdiDot.Fill = (Brush)FindResource(ndi ? "Live" : "Warn");
        NdiText.Text = ndi ? "NDI Runtime installed" : "NDI Runtime not found. The apps need it to send NDI.";
        NdiLink.Visibility = ndi ? Visibility.Collapsed : Visibility.Visible;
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

    private void Link_Navigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private void DarkTitleBar()
    {
        var h = new WindowInteropHelper(this).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
        int caption = 0x00261426;
        DwmSetWindowAttribute(h, 35, ref caption, 4);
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

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_latest == null) { await CheckForUpdate(quiet: false); return; }
        var r = MessageBox.Show(this, $"Download and install Production+ {_latest.Version.ToString(3)}?\n\nSetup closes the Production+ apps that are running (which stops their NDI outputs) and keeps your settings.",
                                "Update Production+", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (r != MessageBoxResult.OK) return;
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
            bool live = await link.InstallModule(await System.IO.File.ReadAllBytesAsync(tgz));
            MessageBox.Show(this, live
                ? "The Production+ module is installed. In Companion add the connection Showstream: Production+ (or use Timer+ to add the Timer+ page)."
                : "The module is installed in Companion's modules folder.\n\nRestart Companion (quit it from the tray icon and open it again) so it loads Showstream: Production+.",
                "Production+", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't install the module:\n\n" + ex.Message, "Production+", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { CompanionBtn.IsEnabled = true; }
    }
}
