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
        if (e.Args.Length >= 3 && e.Args[0] == "--grab")
        {
            string result;
            try { result = Ndi.Grab.Run(e.Args[1], e.Args[2]); } catch (Exception ex) { result = ex.ToString(); }
            File.WriteAllText(e.Args[2] + ".txt", result);
            Shutdown();
            return;
        }
        int si = Array.IndexOf(e.Args, "--settings");
        if (si >= 0 && si + 1 < e.Args.Length) Settings.OverridePath = e.Args[si + 1];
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
