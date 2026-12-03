using System.Runtime.InteropServices;
using System.Windows;

namespace CamPlus;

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
        if (e.Args.Length >= 3 && e.Args[0] == "--grab")
        {
            string result;
            try { result = Ndi.Grab.Run(e.Args[1], e.Args[2]); } catch (Exception ex) { result = ex.ToString(); }
            File.WriteAllText(e.Args[2] + ".txt", result);
            Shutdown();
            return;
        }
        // hidden diagnostic: --export-test <folder>  (writes the PHIL loop and bars-and-tone .mp4 files)
        if (e.Args.Length >= 2 && e.Args[0] == "--export-test")
        {
            var log = new System.Text.StringBuilder();
            void Run(string what, Action a)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var t = new Thread(() => { try { a(); log.AppendLine($"{what}: ok in {sw.Elapsed.TotalSeconds:0.0}s"); } catch (Exception ex) { log.AppendLine($"{what}: {ex}"); } });
                t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
            }
            Run("phil", () => VideoExport.SavePhil(Path.Combine(e.Args[1], "phil.mp4"), 2));
            var bs = new Settings { Width = 1280, Height = 720, FrameRateN = 30000, FrameRateD = 1001 };
            Run("bars", () => VideoExport.SaveBars(Path.Combine(e.Args[1], "bars.mp4"), bs, 10));
            File.WriteAllText(Path.Combine(e.Args[1], "export.txt"), log.ToString());
            Shutdown();
            return;
        }
        int si = Array.IndexOf(e.Args, "--settings");
        if (si >= 0 && si + 1 < e.Args.Length) Settings.OverridePath = Showstream.Theming.SettingsFile.Override = e.Args[si + 1];
        _mutex = new Mutex(true, @"Local\PlaceholderPlus.SingleInstance", out bool first);
        if (!first)
        {
            var h = FindWindow(null, "Placeholder+");
            if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
            Shutdown();
            return;
        }
        base.OnStartup(e);
        var mw = new MainWindow();
        if (e.Args.Contains("--noactivate")) mw.ShowActivated = false;   // open without taking keyboard focus
        mw.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
