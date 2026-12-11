using System.Runtime.InteropServices;
using System.Windows;

namespace PptNdi;

public partial class App : Application
{
    private Mutex? _mutex;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);

    protected override void OnStartup(StartupEventArgs e)
    {
        Showstream.Theming.SettingsFile.WaitForOld(e.Args);
        Showstream.Theming.ThemeManager.Init(this);
        // PPT+.exe --test-follow <file.wav> <script.txt> <out.txt> : Whisper recognition + script matching on a recording (real time)
        if (e.Args.Length >= 4 && e.Args[0] == "--test-follow")
        {
            var lines = new List<string>();
            try
            {
                var text = File.ReadAllText(e.Args[2]);
                var paras = text.Replace("\r\n", "\n").Split('\n').Select(l => new Ppt.NotesParagraph(1, null, new List<Ppt.NotesRun> { new(l, false, false, false) })).ToList();
                var doc = new Ppt.NotesDoc(paras, text);
                var tokens = Capture.ScriptTokens.Tokenize(doc);
                lines.Add($"script words: {tokens.Count} (cues excluded): {string.Join(' ', tokens.Select(t => t.Norm))}");
                var an = new Capture.CadenceAnalyzer();
                using var sf = new Capture.SpeechFollower { SpeakingProbe = () => an.Speaking, Threshold = 0.8 };
                sf.SetScript(tokens);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                int moves = 0;
                sf.PositionChanged += i => { moves++; lock (lines) lines.Add($"{sw.Elapsed.TotalSeconds,5:0.0}s -> word {i + 1}/{tokens.Count} '{tokens[i].Norm}'  score {sf.LastScore:P0}  heard \"{sf.LastHeard}\""); };
                using var wav = new NAudio.Wave.WaveFileReader(e.Args[1]);
                var sp = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(wav);
                int ch = sp.WaveFormat.Channels, rate = sp.WaveFormat.SampleRate;
                var buf = new float[rate / 10 * ch]; var mono = new float[rate / 10]; int n;
                while ((n = sp.Read(buf, 0, buf.Length)) > 0)
                {
                    int m = n / ch;
                    for (int i = 0; i < m; i++) { float s = 0; for (int c = 0; c < ch; c++) s += buf[i * ch + c]; mono[i] = s / ch; }
                    an.Process(mono.AsSpan(0, m), rate);
                    sf.Push(mono.AsSpan(0, m), rate);
                    var wait = wav.CurrentTime - sw.Elapsed; if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                }
                Thread.Sleep(3000);
                lock (lines) lines.Add($"SUMMARY moves={moves} final word {sf.Position}/{tokens.Count} · whisper windows {sf.Windows}, latency avg {(sf.Windows > 0 ? sf.LatencySum / sf.Windows : 0):0.00}s · error '{sf.LastError}'");
            }
            catch (Exception ex) { lines.Add(ex.ToString()); }
            File.WriteAllLines(e.Args[3], lines);
            Shutdown();
            return;
        }

        // PPT+.exe --test-cadence <file.wav> <out.txt> : run the voice-follow analyzer over a recording
        if (e.Args.Length >= 3 && e.Args[0] == "--test-cadence")
        {
            using var wav = new NAudio.Wave.WaveFileReader(e.Args[1]);
            var rd = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(wav);
            var an = new Capture.CadenceAnalyzer();
            if (e.Args.Length >= 5) { an.Prominence = double.Parse(e.Args[3], System.Globalization.CultureInfo.InvariantCulture); an.MinGap = double.Parse(e.Args[4], System.Globalization.CultureInfo.InvariantCulture); }
            int ch = rd.WaveFormat.Channels, rate = rd.WaveFormat.SampleRate;
            var buf = new float[rate / 10 * ch]; var mono = new float[rate / 10];
            int n, speakFrames = 0, frames = 0; double wordsScrolled = 0; var lines = new List<string>();
            while ((n = rd.Read(buf, 0, buf.Length)) > 0)
            {
                int m = n / ch;
                for (int i = 0; i < m; i++) { float s = 0; for (int c = 0; c < ch; c++) s += buf[i * ch + c]; mono[i] = s / ch; }
                an.Process(mono.AsSpan(0, m), rate);
                frames++; if (an.Speaking) { speakFrames++; wordsScrolled += an.WordsPerSec * 0.1; }
                if (frames % 10 == 0) lines.Add($"{frames / 10.0,5:0.0}s speaking={an.Speaking} level={an.LevelDb:0} wpm={an.WordsPerSec * 60:0}");
            }
            lines.Add($"DIAG tries={an.Tries} hits={an.Hits} meanRawWpm={(an.Hits>0? an.RawSum/an.Hits*60/1.45:0):0}");
            lines.Add($"SCROLLED {wordsScrolled:0} words");
            lines.Add($"SUMMARY speaking {100.0 * speakFrames / Math.Max(1, frames):0}% of time, final wpm {an.WordsPerSec * 60:0}");
            File.WriteAllLines(e.Args[2], lines);
            Shutdown();
            return;
        }

        // PPT+.exe --render-stills <folder> : export the four branded standby stills as PNG and exit
        if (e.Args.Length >= 2 && e.Args[0] == "--render-stills")
        {
            var s = Settings.Load();
            Directory.CreateDirectory(e.Args[1]);
            foreach (var (title, sub, name) in new[]
            {
                ("Current Slide", "Waiting for slide show", s.SlideName), ("Next Slide", "Waiting for PowerPoint", s.NextName),
                ("Speaker Notes", "Waiting for PowerPoint", s.NotesName), ("Teleprompter", "Waiting for PowerPoint", s.PrompterName),
            })
            {
                var buf = Outputs.Placeholder.RenderFrame(s.OutputWidth, s.OutputHeight, title, sub, name);
                var bmp = System.Windows.Media.Imaging.BitmapSource.Create(s.OutputWidth, s.OutputHeight, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null, buf, s.OutputWidth * 4);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(e.Args[1], title.Replace(" ", "") + ".png"));
                enc.Save(fs);
            }
            Shutdown();
            return;
        }

        int sd = Array.IndexOf(e.Args, "--settings-dir");
        if (sd >= 0 && sd + 1 < e.Args.Length) { Settings.OverrideDir = e.Args[sd + 1]; Showstream.Theming.SettingsFile.Override = Path.Combine(e.Args[sd + 1], "settings.json"); }
        _mutex = new Mutex(true, @"Local\PptNdiPresenter.SingleInstance", out bool first);
        if (!first)
        {
            // Already running: bring the existing window forward instead of starting a second copy
            var h = FindWindow(null, "PPT+");
            if (h != IntPtr.Zero) { ShowWindow(h, 9 /*SW_RESTORE*/); SetForegroundWindow(h); }
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, a) =>
        {
            Log.Write("UI", a.Exception);
            MessageBox.Show(a.Exception.Message, "PPT+ - error", MessageBoxButton.OK, MessageBoxImage.Error);
            a.Handled = true;
            if (MainWindow is not { IsVisible: true }) Shutdown(1); // the window never opened: quit, or the app keeps running invisible and Production+ can't close or restart it
        };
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
