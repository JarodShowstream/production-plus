using System.Runtime.InteropServices;
using System.Windows;

namespace TimerPlus;

public partial class App : Application
{
    Mutex? _mutex;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

    protected override void OnStartup(StartupEventArgs e)
    {
        Showstream.Theming.SettingsFile.WaitForOld(e.Args);
        Showstream.Theming.ThemeManager.Init(this);
        Showstream.Ndi.FeedMeter.StillApp = true;      // sends only when the picture changes
        // hidden diagnostic: TimerPlus.exe --grab "NDI NAME" out.png [seconds]
        if (e.Args.Length >= 3 && e.Args[0] == "--grab")
        {
            string result;
            double secs = e.Args.Length >= 4 && double.TryParse(e.Args[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 4;
            try { result = Ndi.Grab.Run(e.Args[1], e.Args[2], secs); } catch (Exception ex) { result = ex.ToString(); }
            File.WriteAllText(e.Args[2] + ".txt", result);
            Shutdown();
            return;
        }
        // hidden diagnostic: TimerPlus.exe --test out.txt  (the counting rules, and converting older settings)
        if (e.Args.Length >= 2 && e.Args[0] == "--test")
        {
            File.WriteAllText(e.Args[1], SelfTest.Run());
            Shutdown();
            return;
        }
        // hidden diagnostic: TimerPlus.exe --bench out.txt  (render timings per edge style)
        if (e.Args.Length >= 2 && e.Args[0] == "--bench")
        {
            var sb = new System.Text.StringBuilder();
            foreach (var mode in new[] { "off", "shadow", "glow" })
            {
                var s = new Settings { Shadow = mode };
                s.Tidy();
                var eng = new ClockEngine(s);
                var r = new ClockRenderer(s);
                foreach (var kind in new[] { ClockKind.Timer, ClockKind.Production })
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 10; i++) r.Render(eng.Face(kind, ClockEngine.Now + i));
                    sb.AppendLine($"{mode,-7} {kind,-11} {sw.Elapsed.TotalMilliseconds / 10:0.0} ms/frame");
                }
            }
            // --bench out.txt <png folder>: glow samples at several amounts
            if (e.Args.Length >= 3)
                foreach (var amt in new[] { 0, 15, 40, 70, 100 })
                {
                    var gs = new Settings { Shadow = "glow", ShadowSize = amt, Width = 960, Height = 540 };
                    gs.Tidy();
                    var gr = new ClockRenderer(gs);
                    gr.Render(new ClockEngine(gs).Face(ClockKind.Timer, 0));
                    var bmp = System.Windows.Media.Imaging.BitmapSource.Create(960, 540, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, gr.Buffer, 960 * 4);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using var fs = File.Create(Path.Combine(e.Args[2], $"glow_{amt}.png")); enc.Save(fs);
                }
            File.WriteAllText(e.Args[1], sb.ToString());
            Shutdown();
            return;
        }
        // hidden diagnostic: --companion-test out.txt  (read-only: lists connections and empty pages, stages a page import then aborts it)
        if (e.Args.Length >= 2 && e.Args[0] == "--companion-test")
        {
            var sb = new System.Text.StringBuilder();
            System.Threading.Tasks.Task.Run(async () => {
            try
            {
                int port = CompanionLink.FindPort();
                sb.AppendLine($"port {port}; installed module versions: [{string.Join(",", CompanionLink.InstalledModuleVersions())}]");
                var link = (await CompanionLink.ConnectAsync(port));
                var conns = (await link.Connections());
                sb.AppendLine("connections: " + string.Join("; ", conns.Select(c => $"{c.Value.label}={c.Value.type}")));
                sb.AppendLine("empty pages: " + string.Join(",", await CompanionLink.EmptyPages(port)));
                if (e.Args.Length >= 3)
                {
                    var r = (await link.Upload("importExport.prepareImport", "test.companionconfig", File.ReadAllBytes(e.Args[2])));
                    sb.AppendLine("prepareImport -> " + r?.ToJsonString());
                    await link.Mutation("importExport.abort", null);
                    sb.AppendLine("aborted (no change)");
                }
                await link.DisposeAsync();
            }
            catch (Exception ex) { sb.AppendLine("ERROR " + ex); }
            }).Wait(60000);
            File.WriteAllText(e.Args[1], sb.ToString());
            Shutdown();
            return;
        }
        int si = Array.IndexOf(e.Args, "--settings");
        if (si >= 0 && si + 1 < e.Args.Length) Settings.OverridePath = Showstream.Theming.SettingsFile.Override = e.Args[si + 1];
        _mutex = new Mutex(true, @"Local\TimerPlus.SingleInstance", out bool first);
        if (!first)
        {
            var h = FindWindow(null, "Timer+");
            if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
            Shutdown();
            return;
        }
        base.OnStartup(e);
        var mw = new MainWindow();
        if (e.Args.Contains("--noactivate") || e.Args.Contains("--background")) mw.ShowActivated = false;
        if (e.Args.Contains("--background")) mw.WindowState = WindowState.Minimized;
        mw.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
