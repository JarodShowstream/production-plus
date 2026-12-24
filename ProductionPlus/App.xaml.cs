using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace ProductionPlus;

/// <summary>One exe, three roles: the launcher (default), --sentry (the Sentry+ window) and --agent (tray, no window).</summary>
public partial class App : Application
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);

    private Mutex? _mutex;
    private Agent? _agent;
    private System.Windows.Forms.NotifyIcon? _tray;

    protected override async void OnStartup(StartupEventArgs e)
    {
        Showstream.Theming.ThemeManager.Init(this);
        base.OnStartup(e);
        // Show ready's admin half (started elevated by ShowReady), and a read-only report for tests
        if (e.Args.Length >= 2 && e.Args[0] == "--showready-admin") { int rc = 1; try { rc = ShowReady.AdminMain(e.Args[1], e.Args.Length > 2 ? e.Args[2] : ""); } catch { } Shutdown(rc); return; }
        if (e.Args.Length >= 2 && e.Args[0] == "--showready-dryrun") { System.IO.File.WriteAllText(e.Args[1], ShowReady.DryRun()); Shutdown(0); return; }
        bool agent = e.Args.Contains("--agent"), sentry = e.Args.Contains("--sentry"), local = e.Args.Contains("--local");
        string role = agent ? "Agent" : sentry ? "Sentry" : "Launcher";
        _mutex = new Mutex(true, @"Local\ProductionPlus." + role + (local ? ".test" : ""), out bool first);   // --local tests run beside the real copy
        if (!first)
        {
            var h = agent ? IntPtr.Zero : FindWindow(null, sentry ? "Sentry+" : "Production+");
            if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
            Shutdown(); return;
        }
        if (agent) { await RunAgent(local); return; }

        if (!local) EnsureAgent();
        Window w = sentry ? new SentryWindow(local) : new MainWindow();
        if (e.Args.Contains("--noactivate") || e.Args.Contains("--background")) w.ShowActivated = false;
        // hidden check (with --local): --shot out.png [other]  draws the window off screen, without focus, on a tab, and quits
        int shot = Array.IndexOf(e.Args, "--shot");
        if (local && shot >= 0 && shot + 1 < e.Args.Length && w is MainWindow mw)
        {
            w.ShowActivated = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -20000; w.ShowInTaskbar = false;
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };   // after the first refreshes have drawn the tabs
            t.Tick += (_, _) =>
            {
                t.Stop();
                if (e.Args.Contains("other")) mw.ShowTab("other");
                w.Dispatcher.BeginInvoke(() =>
                {
                    var el = (FrameworkElement)w.Content;
                    var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)el.ActualWidth, (int)el.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    var bg = new System.Windows.Media.DrawingVisual();
                    using (var dc = bg.RenderOpen()) dc.DrawRectangle(w.Background, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                    bmp.Render(bg); bmp.Render(el);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using (var f = System.IO.File.Create(e.Args[shot + 1])) enc.Save(f);
                    Shutdown();
                }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            };
            t.Start();
        }
        w.Show();
    }

    /// <summary>Installed copies only: the agent must always be there, so put its start-up entry back and start it if it is missing.</summary>
    private static void EnsureAgent()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\ProductionPlus"))
                if (!string.Equals((k?.GetValue("InstallLocation") as string)?.TrimEnd('\\'), AppContext.BaseDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                run.SetValue("ProductionPlusAgent", $"\"{Environment.ProcessPath}\" --agent");
            if (Mutex.TryOpenExisting(@"Local\ProductionPlus.Agent", out var m)) { m.Dispose(); return; }
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--agent") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { LogError(ex); }
    }

    private async Task RunAgent(bool local)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, x) => { LogError(x.Exception); x.Handled = true; };
        // the tray icon is a convenience: if it can't be made, the agent still runs
        try { MakeTray(); } catch (Exception ex) { LogError(ex); }
        _ = RemoteControl.Run(local);
        // never sit there doing nothing (e.g. the port is still taken by the copy an update is closing): keep trying
        string last = "";
        while (true)
        {
            var agent = new Agent(local);
            try { await agent.StartAsync(); _agent = agent; if (_tray != null) _tray.Text = "Production+ agent"; return; }
            catch (Exception ex)
            {
                try { await agent.DisposeAsync(); } catch { }
                string why = ex.GetBaseException().Message;
                if (why != last)
                {
                    last = why; LogError(ex);
                    if (_tray != null) { _tray.Text = "Production+ agent: not working, retrying"; if (!local) _tray.ShowBalloonTip(8000, "Production+ agent", $"Sentry+ can't see this PC yet: {why}", System.Windows.Forms.ToolTipIcon.Warning); }
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }

    private void MakeTray()
    {
        var tray = new System.Windows.Forms.NotifyIcon { Text = "Production+ agent", Icon = System.Drawing.SystemIcons.Application };
        try { using var s = GetResourceStream(new Uri("pack://application:,,,/Assets/sentryplus.ico")).Stream; tray.Icon = new System.Drawing.Icon(s, 32, 32); } catch (Exception ex) { LogError(ex); }
        void Open(string args) => Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = true });
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Sentry+", null, (_, _) => Open("--sentry"));
        menu.Items.Add("Open Production+", null, (_, _) => Open(""));
        // a way back in after a crash, even with Production+ and Sentry+ closed
        var start = new System.Windows.Forms.ToolStripMenuItem("Start an app");
        foreach (var a in Suite.Apps.Where(a => System.IO.File.Exists(a.Path)))
            start.DropDownItems.Add(a.Name, null, (_, _) => { using var p = a.Running(); if (p == null) Process.Start(new ProcessStartInfo(a.Path) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = true })?.Dispose(); });
        start.DropDownOpening += (_, _) => { int i = 0; foreach (var a in Suite.Apps.Where(a => System.IO.File.Exists(a.Path))) { using var p = a.Running(); start.DropDownItems[i++].Enabled = p == null; } };
        if (start.DropDownItems.Count > 0) menu.Items.Add(start);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Remote+ setup…", null, (_, _) => RemoteSetupWindow.ShowOrFocus());
        // the secret spot: only shown when the menu is opened with Shift held
        var remote = new System.Windows.Forms.ToolStripMenuItem();
        remote.Click += (_, _) =>
        {
            bool off = !RemoteControl.Load().Off;
            try { RemoteControl.SetOff(off); } catch (Exception ex) { LogError(ex); return; }
            _tray?.ShowBalloonTip(5000, "Production+ agent", off ? "Remote+ is off on this PC. Anyone connected was dropped." : "Remote+ is on again on this PC.", System.Windows.Forms.ToolTipIcon.Info);
        };
        menu.Items.Add(remote);
        menu.Opening += (_, _) =>
        {
            remote.Visible = (System.Windows.Forms.Control.ModifierKeys & System.Windows.Forms.Keys.Shift) != 0;
            remote.Text = RemoteControl.Load().Off ? "Turn Remote+ back on" : "Turn off Remote+ on this PC";
        };
        menu.Items.Add("Exit agent (Sentry+ can't see this PC)", null, (_, _) => Shutdown());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Open("--sentry");
        tray.Visible = true;
        _tray = tray;
    }

    public static void LogError(Exception ex)
    {
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(Suite.DataDir, "agent.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}"); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        if (_agent != null) Task.Run(async () => await _agent.DisposeAsync()).Wait(3000);
        base.OnExit(e);
    }
}
