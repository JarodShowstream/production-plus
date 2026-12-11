using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace PptNdi;

public partial class App : Application
{
    private Mutex? _mutex;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);

    protected override void OnStartup(StartupEventArgs e)
    {
        Showstream.Theming.SettingsFile.WaitForOld(e.Args);
        Showstream.Theming.ThemeManager.Init(this);
        DispatcherUnhandledException += (_, ex) => { Log.Write("UI", ex.Exception); ex.Handled = true; if (MainWindow is not { IsVisible: true }) Shutdown(1); }; // the window never opened: quit, or the app keeps running invisible and Production+ can't close or restart it

        // hidden diagnostic: PromptPlus.exe --grab "NDI NAME" out.png
        if (e.Args.Length >= 3 && e.Args[0] == "--grab")
        {
            string result;
            try { result = Ndi.Grab.Run(e.Args[1], e.Args[2]); } catch (Exception ex) { result = ex.ToString(); }
            File.WriteAllText(e.Args[2] + ".txt", result);
            Shutdown();
            return;
        }

        // hidden diagnostic: PromptPlus.exe --test-io <script file> <out.rtf>  (import → script → save → reload)
        if (e.Args.Length >= 3 && e.Args[0] == "--test-io")
        {
            string r;
            try
            {
                string Describe(System.Windows.Documents.FlowDocument fd)
                {
                    var d = Script.ScriptIO.ToDoc(fd);
                    var heads = d.Paragraphs.Where(p => p.Heading).Select(p => Ppt.NotesDoc.TextOf(p)).ToList();
                    int dirs = d.Paragraphs.Count(p => p.Direction), bold = d.Paragraphs.Sum(p => p.Runs.Count(x => x.Bold)), ital = d.Paragraphs.Sum(p => p.Runs.Count(x => x.Italic));
                    int colored = d.Paragraphs.Sum(p => p.Runs.Count(x => x.Color != null));
                    int words = d.PlainText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                    return $"{d.Paragraphs.Count} paragraphs, {words} words, {heads.Count} sections [{string.Join(" | ", heads.Take(6))}{(heads.Count > 6 ? " | …" : "")}], {dirs} directions, {bold} bold runs, {ital} italic runs, {colored} coloured runs";
                }
                var fd1 = new System.Windows.Documents.FlowDocument();
                Script.ScriptIO.Load(fd1, e.Args[1]);
                var a = Describe(fd1);
                Script.ScriptIO.Save(fd1, e.Args[2]);
                var fd2 = new System.Windows.Documents.FlowDocument();
                Script.ScriptIO.Load(fd2, e.Args[2]);
                var b = Describe(fd2);
                r = $"import : {a}\nsaved  : {b}\nmatch  : {a == b}";
            }
            catch (Exception ex) { r = ex.ToString(); }
            File.WriteAllText(e.Args[2] + ".txt", r);
            Shutdown();
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--whisper-load")
        {
            var o = new System.Text.StringBuilder();
            void W(string s) { o.AppendLine(s); File.WriteAllText(e.Args[1], o.ToString()); }
            W("start, thread " + Environment.CurrentManagedThreadId);
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                if (System.Text.RegularExpressions.Regex.IsMatch(m.ModuleName, "msvcp|vcruntime|vcomp|ucrt|concrt|ggml|whisper", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    W($"MODULE {m.ModuleName} {m.FileVersionInfo.FileVersion} {m.FileName}");
            using var reg = Whisper.net.Logger.LogProvider.AddLogger((l, m) => W($"[{l}] {m?.Trim()}"));
            W(Whisper.net.WhisperFactory.GetRuntimeInfo());
            using var fct = Whisper.net.WhisperFactory.FromPath(Capture.SpeechFollower.ModelPath);
            W("loaded");
            Shutdown(); return;
        }
        // hidden diagnostic: PromptPlus.exe --play-ndi <wav> <ndi name>  (plays a WAV as a live NDI audio source)
        if (e.Args.Length >= 3 && e.Args[0] == "--play-ndi")
        {
            if (Ndi.NdiLib.Initialize(out _))
            {
                using var snd = new Ndi.NdiSender(e.Args[2], clockVideo: false);
                using var reader = new NAudio.Wave.WaveFileReader(e.Args[1]);
                var sp = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(reader);
                int rate = sp.WaveFormat.SampleRate, ch = sp.WaveFormat.Channels, chunk = rate / 50;
                var inter = new float[chunk * ch]; var planar = new float[chunk * ch];
                Thread.Sleep(2500);   // let receivers connect
                var sw = Stopwatch.StartNew(); long sent = 0; int n;
                while ((n = sp.Read(inter, 0, inter.Length)) > 0)
                {
                    int frames = n / ch;
                    for (int i = 0; i < frames; i++) for (int c2 = 0; c2 < ch; c2++) planar[c2 * frames + i] = inter[i * ch + c2];
                    unsafe { fixed (float* pl = planar) snd.SendAudio((IntPtr)pl, rate, ch, frames); }
                    sent += frames;
                    var ahead = sent / (double)rate - sw.Elapsed.TotalSeconds; if (ahead > 0.02) Thread.Sleep((int)(ahead * 1000) - 10);
                }
                Thread.Sleep(1500);
            }
            Shutdown(); return;
        }
        // hidden diagnostic: PromptPlus.exe --test-follow <speech.wav> <script file> <out.txt>
        if (e.Args.Length >= 4 && e.Args[0] == "--test-follow")
        {
            var log = new System.Text.StringBuilder();
            try
            {
                var fd = new System.Windows.Documents.FlowDocument();
                Script.ScriptIO.Load(fd, e.Args[2]);
                var doc = Script.ScriptIO.ToDoc(fd);
                var tokens = Capture.ScriptTokens.Tokenize(doc);
                log.AppendLine($"script: {tokens.Count} spoken words (cues excluded): {string.Join(' ', tokens.Select(t => t.Norm))}");
                var an = new Capture.CadenceAnalyzer();
                using var sf = new Capture.SpeechFollower { SpeakingProbe = () => an.Speaking, Threshold = 0.8 };
                sf.SetScript(tokens);
                var sw = Stopwatch.StartNew();
                int moves = 0;
                sf.PositionChanged += i => { moves++; log.AppendLine($"{sw.Elapsed.TotalSeconds,5:0.0}s  -> word {i + 1}/{tokens.Count} '{tokens[i].Norm}'  score {sf.LastScore:P0}  heard \"{sf.LastHeard}\""); };
                using var reader = new NAudio.Wave.WaveFileReader(e.Args[1]);
                var sp = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(reader);
                int rate = sp.WaveFormat.SampleRate, ch = sp.WaveFormat.Channels, chunk = rate / 10;
                var buf = new float[chunk * ch]; var mono = new float[chunk];
                int n;
                while ((n = sp.Read(buf, 0, buf.Length)) > 0)
                {
                    int frames = n / ch;
                    for (int i = 0; i < frames; i++) { float s = 0; for (int c = 0; c < ch; c++) s += buf[i * ch + c]; mono[i] = s / ch; }
                    an.Process(mono.AsSpan(0, frames), rate);
                    sf.Push(mono.AsSpan(0, frames), rate);
                    var due = TimeSpan.FromSeconds(reader.CurrentTime.TotalSeconds);   // play in real time
                    var wait = due - sw.Elapsed; if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                }
                Thread.Sleep(3000);
                log.AppendLine($"audio {reader.TotalTime.TotalSeconds:0.0}s · {moves} moves · final word {sf.Position}/{tokens.Count} · whisper windows {sf.Windows}, latency avg {(sf.Windows > 0 ? sf.LatencySum / sf.Windows : 0):0.00}s max {sf.LatencyMax:0.00}s · error '{sf.LastError}'");
            }
            catch (Exception ex) { log.AppendLine(ex.ToString()); }
            File.WriteAllText(e.Args[3], log.ToString());
            Shutdown();
            return;
        }
        int sd = Array.IndexOf(e.Args, "--settings-dir");   // checks: separate settings, as in PPT+
        if (sd >= 0 && sd + 1 < e.Args.Length) { Settings.OverrideDir = e.Args[sd + 1]; Showstream.Theming.SettingsFile.Override = System.IO.Path.Combine(e.Args[sd + 1], "settings.json"); }
        _mutex = new Mutex(true, @"Local\PromptPlus.SingleInstance", out bool first);
        if (!first)
        {
            var me = Process.GetCurrentProcess();
            var other = Process.GetProcessesByName(me.ProcessName).FirstOrDefault(p => p.Id != me.Id && p.MainWindowHandle != IntPtr.Zero);
            if (other != null) { ShowWindow(other.MainWindowHandle, 9); SetForegroundWindow(other.MainWindowHandle); }
            Shutdown();
            return;
        }
        base.OnStartup(e);
        var w = new MainWindow();
        if (e.Args.Contains("--background")) { w.ShowActivated = false; w.WindowState = WindowState.Minimized; }   // test runs: never steal focus
        if (e.Args.Contains("--noactivate")) w.ShowActivated = false;
        if (e.Args.Contains("--prompt-mode")) w.Loaded += (_, _) => w.EnterPromptMode();   // open straight into prompt mode
        w.Show();
        var file = e.Args.FirstOrDefault(a => !a.StartsWith("--") && File.Exists(a));
        if (file != null) w.OpenFile(file);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
