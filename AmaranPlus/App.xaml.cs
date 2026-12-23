using System.Windows;

namespace AmaranPlus;

public partial class App : Application
{
    readonly CancellationTokenSource _stop = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // hidden check: AmaranPlus.exe --selftest out.txt  runs the engine against a fake amaran app and writes PASS/FAIL lines
        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            int code;
            try { (code, var report) = Task.Run(SelfTest.Run).GetAwaiter().GetResult(); File.WriteAllText(e.Args[1], report); }
            catch (Exception ex) { File.WriteAllText(e.Args[1], ex.ToString()); code = 1; }
            Shutdown(code); return;
        }
        // --settings file.json: a test copy with its own settings (and port); only the normal copy is one-per-PC
        int si = Array.IndexOf(e.Args, "--settings");
        string? file = si >= 0 && si + 1 < e.Args.Length ? Path.GetFullPath(e.Args[si + 1]) : null;
        // one copy per PC: a second would fight the first over the lights and the port
        _single = new Mutex(true, file == null ? @"Local\AmaranPlus" : @"Local\AmaranPlusTest", out bool first);
        if (!first) { MessageBox.Show("Amaran+ is already running.", "Amaran+"); Shutdown(); return; }

        Showstream.Theming.ThemeManager.Init(this);
        DispatcherUnhandledException += (_, x) => { x.Handled = true; MessageBox.Show(x.Exception.Message, "Amaran+"); };
        base.OnStartup(e);
        var rig = _rig = new Rig(file);
        rig.Start(_stop.Token);
        var server = new Server(rig, rig.S.Settings.RemotePort);
        string? serverError = null;
        try { Task.Run(server.StartAsync).GetAwaiter().GetResult(); }   // off the window thread, or awaiting it here deadlocks
        catch (Exception ex) { serverError = $"The control page couldn't start on port {server.Port}: {ex.Message}"; }
        var w = new MainWindow(rig, server, serverError);
        if (e.Args.Contains("--noactivate") || e.Args.Contains("--background")) w.ShowActivated = false;
        if (e.Args.Contains("--background")) w.WindowState = WindowState.Minimized;
        w.Show();
    }
    Mutex? _single;
    Rig? _rig;

    // levels and the master aren't saved on every fader move, so keep where they ended up
    protected override void OnExit(ExitEventArgs e) { _stop.Cancel(); try { _rig?.Save(); } catch { } base.OnExit(e); }
}
