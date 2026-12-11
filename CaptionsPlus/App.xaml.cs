using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CaptionsPlus;

public partial class App : Application
{
    Mutex? _mutex;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    struct PowerThrottling { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);

    protected override void OnStartup(StartupEventArgs e)
    {
        Showstream.Theming.SettingsFile.WaitForOld(e.Args);
        Showstream.Theming.ThemeManager.Init(this);
        // normal priority: below it, a busy PC starves the speech engine completely. The CPU cores setting is what keeps it light.
        // And no Windows power throttling while the window is minimised or covered.
        var off = new PowerThrottling { Version = 1, ControlMask = 1 };
        SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref off, Marshal.SizeOf<PowerThrottling>());

        // hidden test: CaptionsPlus.exe --test recording.wav outdir [adv] [confirm 1-4] [rollup|popon]
        //   plays the recording in real time through the whole chain and writes captions.txt, report.txt and frames
        if (e.Args.Length >= 3 && e.Args[0] == "--test")
        {
            int code = 0;
            try { RunTest(e.Args[1], e.Args[2], e.Args.Skip(3).ToArray()); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(e.Args[2], "report.txt"), ex.ToString()); code = 1; }
            Shutdown(code); return;
        }
        // hidden: --bench out.txt  (render time per frame while scrolling)
        if (e.Args.Length >= 2 && e.Args[0] == "--bench") { File.WriteAllText(e.Args[1], Bench()); Shutdown(); return; }
        // hidden: --grab "NDI NAME" out.png [seconds]
        if (e.Args.Length >= 3 && e.Args[0] == "--grab")
        {
            string result;
            try { result = Ndi.Grab.Run(e.Args[1], e.Args[2], e.Args.Length > 3 ? double.Parse(e.Args[3], System.Globalization.CultureInfo.InvariantCulture) : 4); } catch (Exception ex) { result = ex.ToString(); }
            File.WriteAllText(e.Args[2] + ".txt", result); Shutdown(); return;
        }

        int sd = Array.IndexOf(e.Args, "--settings-dir");   // checks: separate settings, as in PPT+
        if (sd >= 0 && sd + 1 < e.Args.Length) { Settings.OverrideDir = e.Args[sd + 1]; Showstream.Theming.SettingsFile.Override = System.IO.Path.Combine(e.Args[sd + 1], "settings.json"); }
        _mutex = new Mutex(true, @"Local\CaptionsPlus.SingleInstance", out bool first);
        if (!first && !e.Args.Contains("--test-instance"))   // --test-instance: a second copy for checks, leaves the running one alone
        {
            var h = FindWindow(null, "Captions+");
            if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
            Shutdown(); return;
        }
        DispatcherUnhandledException += (_, x) => { Log.Write("UI", x.Exception); x.Handled = true; if (MainWindow is not { IsVisible: true }) Shutdown(1); }; // the window never opened: quit, or the app keeps running invisible and Production+ can't close or restart it
        base.OnStartup(e);
        var w = new MainWindow();
        if (e.Args.Contains("--noactivate")) w.ShowActivated = false;
        w.Show();
    }

    static string Bench()
    {
        var s = new Settings();
        var src = new List<Captioner.Source> { new(0, "HOST", "#FFD60A", -42), new(1, "GUEST", "#5AC8FA", -42) };
        s.Advanced = true;
        var board = new CaptionBoard(s, src);
        var r = new CaptionRenderer(s, src);
        var sb = new StringBuilder();
        var words = "The quick brown fox jumps over the lazy dog while the band plays on and everyone in the room starts to clap along".Split(' ');
        var sw = Stopwatch.StartNew(); int frames = 0;
        for (int i = 0; i < 120; i++)
        {
            if (i % 6 == 0) board.Add((i / 30) % 2, new List<Word> { new(words[(i / 6) % words.Length]) });
            r.Render(board, 1 / 30.0, out _); frames++;
            Thread.Sleep(5);
        }
        double ms = (sw.Elapsed.TotalMilliseconds - 120 * 5) / frames;
        sb.AppendLine($"{ms:0.0} ms per frame (1920x1080, shadow on, block box), {frames} frames");
        return sb.ToString();
    }

    static void RunTest(string wav, string outDir, string[] opts)
    {
        Directory.CreateDirectory(outDir);
        var rules = new TextRules(new Settings());
        string Out(string heard) { var (w, used) = rules.Apply(rules.Tokens(heard), 0, false); return used + ":" + string.Join(' ', w.Select(x => x.Text)); }
        if (Out("we use V Mix") != "4:we use vMix" || Out("we use V") != "2:we use" || Out("hello there everyone") != "3:hello there everyone")
            throw new Exception("glossary check failed: " + Out("we use V Mix") + " | " + Out("we use V") + " | " + Out("hello there everyone"));
        string Join(List<Word> w) => string.Join(' ', w.Select(x => x.Text));
        if (Join(Captioner.DropLoop(rules.Tokens("They reach many people every week. First is funding. They reach many people every week."))) != "They reach many people every week. First is funding."
            || Join(Captioner.DropOverlap(rules.Tokens("a borrowed projector. Today they"), rules.Tokens("Today they reach thousands"))) != "reach thousands")
            throw new Exception("repeat check failed");
        var s = new Settings { Advanced = opts.Contains("adv") };
        foreach (var o in opts) if (int.TryParse(o, out var c) && c is >= 1 and <= 4) s.Confirm = c;
        if (opts.Contains("popon")) { s.Mode = "popon"; s.Lines = 1; s.MaxChars = 70; }
        s.Gpu = opts.Contains("gpu");
        var src = Session.SourcesFor(s);
        var board = new CaptionBoard(s, src);
        var r = new CaptionRenderer(s, src);
        var log = new StringBuilder();
        var clock = Stopwatch.StartNew();
        var cap = new Captioner(s, src);
        cap.Status += st => log.AppendLine($"{clock.Elapsed.TotalSeconds,7:0.00}  status: {st}");
        var snaps = new Queue<double>();
        board.BlockShown += b => { lock (log) log.AppendLine($"{clock.Elapsed.TotalSeconds,7:0.00}  SHOWN: {b}"); };
        cap.Words += (i, w) =>
        {
            lock (log) log.AppendLine($"{clock.Elapsed.TotalSeconds,7:0.00}  {(src[i].Label.Length > 0 ? src[i].Label : "ch" + (src[i].Channel + 1))}: {string.Join(' ', w.Select(x => x.Text))}   (released {cap.LastLatency:0.00}s after the audio it came from)");
            board.Add(i, w);
        };
        cap.PhraseEnded += i => { board.PhraseEnded(i); lock (snaps) snaps.Enqueue(clock.Elapsed.TotalSeconds + 0.6); lock (log) log.AppendLine($"{clock.Elapsed.TotalSeconds,7:0.00}  -- phrase end"); };
        var load = Stopwatch.StartNew();
        cap.Start(Captioner.ModelPath()).Wait();
        double loadSec = load.Elapsed.TotalSeconds;
        var proc = Process.GetCurrentProcess(); var cpu0 = proc.TotalProcessorTime; var wall0 = Stopwatch.StartNew();
        var input = MultiInput.FromFile(wav);
        log.AppendLine($"{clock.Elapsed.TotalSeconds,7:0.00}  AUDIO");
        bool ended = false; input.Ended += () => ended = true;
        input.Frame += cap.Feed;
        bool moving = true; int seen = -1;
        double renderMs = 0; int renders = 0, shots = 0; double endAt = double.MaxValue, last = clock.Elapsed.TotalSeconds;
        while (clock.Elapsed.TotalSeconds < endAt)
        {
            if (ended && endAt == double.MaxValue) endAt = clock.Elapsed.TotalSeconds + 6;
            double now = clock.Elapsed.TotalSeconds;
            var sw = Stopwatch.StartNew();
            // same rule as the live output: draw only when something changed
            if (seen != board.Version || moving || board.TimerDue) { seen = board.Version; r.Render(board, now - last, out moving); renderMs += sw.Elapsed.TotalMilliseconds; renders++; }
            last = now;
            bool snap = false; lock (snaps) if (snaps.Count > 0 && snaps.Peek() <= now) { snaps.Dequeue(); snap = true; }
            if (snap && shots < 8) Save(r, Path.Combine(outDir, $"frame{++shots}.png"));
            Thread.Sleep(33);
        }
        double cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds / wall0.Elapsed.TotalSeconds / Environment.ProcessorCount * 100;
        input.Dispose(); cap.Dispose();
        File.WriteAllText(Path.Combine(outDir, "captions.txt"), log.ToString());
        File.WriteAllText(Path.Combine(outDir, "report.txt"),
            $"engine: {(cap.OnGpu ? "GPU" : "CPU")}, input: {input.Description}\nmodel load {loadSec:0.0}s, threads {s.Threads}, confirm {s.Confirm}, mode {s.Mode}\n" +
            $"transcriptions: {cap.Decodes}, {cap.DecodeSec:0.0}s of work for {cap.AudioSec:0.0}s of audio read (real-time factor {cap.DecodeSec / Math.Max(0.1, cap.AudioSec):0.00})\n" +
            $"release delay: last {cap.LastLatency:0.00}s, worst {cap.MaxLatency:0.00}s (time from the end of the audio a reading used to its words appearing)\n" +
            $"process CPU: {cpu:0.0}% of the whole machine ({Environment.ProcessorCount} logical cores), whole test\n" +
            $"render: {renderMs / Math.Max(1, renders):0.0} ms per frame\n");
    }

    static void Save(CaptionRenderer r, string path)
    {
        var bmp = BitmapSource.Create(r.Width, r.Height, 96, 96, PixelFormats.Bgra32, null, r.Frame, r.Width * 4);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path); enc.Save(f);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
