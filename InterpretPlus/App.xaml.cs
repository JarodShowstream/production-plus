using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using NAudio.Wave;

namespace InterpretPlus;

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
        // hidden test: InterpretPlus.exe --test floor.wav outdir [lookahead]
        //   runs the floor through the pipeline in real time with the local engine and writes en.wav, fr.wav and report.txt
        if (e.Args.Length >= 3 && e.Args[0] == "--test")
        {
            int code = 0;
            var t = new Thread(() => { try { RunTest(e.Args[1], e.Args[2], e.Args.Length > 3 ? double.Parse(e.Args[3], System.Globalization.CultureInfo.InvariantCulture) : 1.5).Wait(); } catch (Exception ex) { File.WriteAllText(Path.Combine(e.Args[2], "report.txt"), ex.ToString()); code = 1; } });
            t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
            Shutdown(code);
            return;
        }
        int sd = Array.IndexOf(e.Args, "--settings-dir");   // checks: separate settings, as in PPT+
        if (sd >= 0 && sd + 1 < e.Args.Length) { Settings.OverrideDir = e.Args[sd + 1]; Showstream.Theming.SettingsFile.Override = System.IO.Path.Combine(e.Args[sd + 1], "settings.json"); }
        _mutex = new Mutex(true, @"Local\InterpretPlus.SingleInstance", out bool first);
        if (!first)
        {
            var h = FindWindow(null, "Interpret+");
            if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
            Shutdown(); return;
        }
        base.OnStartup(e);
        var w = new MainWindow();
        if (e.Args.Contains("--noactivate")) w.ShowActivated = false;
        w.Show();
    }

    static async Task RunTest(string floor, string outDir, double lookahead)
    {
        Directory.CreateDirectory(outDir);
        var s = new Settings { LookaheadSec = lookahead };
        using var engine = new LocalEngine(LocalEngine.DefaultPack());
        var sw = Stopwatch.StartNew();
        await engine.Start();
        double loadSec = sw.Elapsed.TotalSeconds;
        var p = new Pipeline(s, engine);
        var entries = new List<TranscriptEntry>();
        p.Transcript += t => { lock (entries) entries.Add(t); };
        p.Status += st => File.AppendAllText(Path.Combine(outDir, "progress.txt"), "PIPE " + st + Environment.NewLine);
        // pull both channels in real time into WAV files (instead of sound devices)
        var en = new WaveFileWriter(Path.Combine(outDir, "en.wav"), p.En.Out.WaveFormat);
        var fr = new WaveFileWriter(Path.Combine(outDir, "fr.wav"), p.Fr.Out.WaveFormat);
        var done = new TaskCompletionSource();
        var input = FloorInput.FromFile(floor, false);
        input.Ended += () => done.TrySetResult();
        engine.Status += st => File.AppendAllText(Path.Combine(outDir, "progress.txt"), "STATUS " + st + "\n");
        long fed = 0; var prog = Path.Combine(outDir, "progress.txt");
        input.Audio += (b, n) => { var t0 = Stopwatch.GetTimestamp(); p.Feed(b, n); fed += n; var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (fed % (48000 * 2) < n) File.AppendAllText(prog, $"{fed / 48000.0:0.0}s fed, feed took {ms:0.0} ms, wall {sw.Elapsed.TotalSeconds:0.0}s\n"); };
        var buf = new float[960 * 2];
        bool stopPump = false;
        var pump = Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew(); long written = 0;
            while (!Volatile.Read(ref stopPump))
            {
                p.En.Out.Read(buf, 0, buf.Length); en.WriteSamples(buf, 0, buf.Length);
                p.Fr.Out.Read(buf, 0, buf.Length); fr.WriteSamples(buf, 0, buf.Length);
                written += 960;
                double ahead = written / 48000.0 - clock.Elapsed.TotalSeconds;
                if (ahead > 0.01) await Task.Delay((int)(ahead * 1000));
            }
        });
        await done.Task;
        File.AppendAllText(prog, "ended\n");
        await Task.Delay(12000);            // let the last segments finish and speak
        stopPump = true;
        await pump;
        File.AppendAllText(prog, "after delay\n");
        input.Dispose();
        File.AppendAllText(prog, "input disposed\n");
        en.Dispose(); fr.Dispose();
        File.AppendAllText(prog, "wavs closed\n");
        var sb = new StringBuilder();
        sb.AppendLine($"engine load {loadSec:0.0}s; lookahead {lookahead:0.0}s; segments {entries.Count}; avg delay (end of speech -> translation ready) {p.AvgDelay:0.00}s");
        foreach (var t in entries.OrderBy(x => x.Id))
            sb.AppendLine($"[{t.Start:mm\\:ss\\.f}-{t.End:mm\\:ss\\.f}] {t.Lang.ToUpperInvariant()} delay {t.DelaySec:0.00}s ({t.Timing})\n    {t.Text}\n    -> {t.Translation}");
        File.WriteAllText(Path.Combine(outDir, "report.txt"), sb.ToString());
        p.Dispose();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
