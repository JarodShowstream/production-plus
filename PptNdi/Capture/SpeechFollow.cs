using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PptNdi.Ppt;
using Whisper.net;

namespace PptNdi.Capture;

/// <summary>One spoken word of the script, with where it sits in its paragraph.</summary>
public readonly record struct ScriptToken(int Para, int Char, int Len, string Norm);

public static class ScriptTokens
{
    private static readonly Regex Word = new(@"[\p{L}\p{N}']+", RegexOptions.Compiled);

    public static string ParagraphText(NotesParagraph p) => NotesDoc.TextOf(p);

    /// <summary>Words the presenter is expected to say: stage directions and cue text are left out.</summary>
    public static List<ScriptToken> Tokenize(NotesDoc doc)
    {
        var list = new List<ScriptToken>();
        for (int i = 0; i < doc.Paragraphs.Count; i++)
        {
            var p = doc.Paragraphs[i];
            if (p.Direction || p.Heading) continue;   // directions and section titles aren't spoken
            var text = ParagraphText(p);
            var cue = new bool[text.Length + 1];
            var mask = CueMask(text);
            for (int k = 0; k < mask.Length; k++) cue[k] = mask[k];
            int pos = 0;
            foreach (var r in p.Runs) { if (r.Cue) for (int k = pos; k < pos + r.Text.Length && k < cue.Length; k++) cue[k] = true; pos += r.Text.Length; }
            foreach (Match m in Word.Matches(text))
            {
                if (cue[m.Index]) continue;
                var n = Normalize(m.Value);
                if (n.Length > 0) list.Add(new ScriptToken(i, m.Index, m.Length, n));
            }
        }
        return list;
    }

    /// <summary>
    /// Cue / stage-prompt characters: from '&gt;' to the end of the line; from a '/' that starts a word
    /// (so "and/or" stays spoken) to the end of the line; '(' … ')' and '[' … ']' (to the line end if unclosed).
    /// </summary>
    public static bool[] CueMask(string text)
    {
        var m = new bool[text.Length];
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '>' || (c == '/' && (i == 0 || char.IsWhiteSpace(text[i - 1]))))
            {
                int e = i; while (e < text.Length && text[e] != '\n' && text[e] != '\v') e++;
                for (int k = i; k < e; k++) m[k] = true;
                i = e; continue;
            }
            if (c == '(' || c == '[')
            {
                char close = c == '(' ? ')' : ']';
                int e = i + 1; while (e < text.Length && text[e] != close && text[e] != '\n' && text[e] != '\v') e++;
                int end = e < text.Length && text[e] == close ? e + 1 : e;
                for (int k = i; k < end; k++) m[k] = true;
                i = end; continue;
            }
            i++;
        }
        return m;
    }

    public static string Normalize(string w)
    {
        var sb = new StringBuilder(w.Length);
        foreach (var c in w.ToLowerInvariant().Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }
}

/// <summary>
/// Matches recognised words against the script. The text only moves when the last few heard words match
/// a stretch of the script at or above the accuracy threshold. Near the current spot a short match is
/// enough; jumping further (the presenter skipped ahead or went back) needs a longer, stronger match that
/// is seen twice in a row, so a common phrase elsewhere in the script can't yank the text away.
/// </summary>
public sealed class ScriptAligner
{
    private string[] _script = Array.Empty<string>();
    private readonly List<string> _heard = new();
    public int Position { get; private set; }          // index of the next word the speaker is expected to say
    public double LastScore { get; private set; }
    public string LastHeard { get; private set; } = "";
    public double Threshold = 0.8;
    public int Count => _script.Length;
    private int _pendingJump = -1;

    public void SetScript(IEnumerable<string> words) { _script = words.ToArray(); Position = 0; _heard.Clear(); LastScore = 0; LastHeard = ""; _pendingJump = -1; }
    public void Reset(int position = 0) { Position = Math.Clamp(position, 0, _script.Length); _heard.Clear(); _pendingJump = -1; }

    /// <summary>Replace the heard words with the latest transcript window. Returns true when the position moved.</summary>
    public bool SetHeard(IEnumerable<string> words)
    {
        _heard.Clear();
        foreach (var w in words) { var n = ScriptTokens.Normalize(w); if (n.Length > 0) _heard.Add(n); }
        if (_heard.Count > 14) _heard.RemoveRange(0, _heard.Count - 14);
        LastHeard = string.Join(' ', _heard.TakeLast(8));
        if (_script.Length == 0 || _heard.Count == 0) return false;

        // 1) near the current spot
        if (TryMatch(Math.Max(0, Position - 6), Math.Min(_script.Length - 1, Position + 40), 3, Threshold, out int end, out double score))
        {
            _pendingJump = -1;
            return MoveTo(end, score);
        }
        // 2) anywhere (presenter skipped forward or went back): longer + stronger, and confirmed twice
        if (TryMatch(0, _script.Length - 1, 4, Math.Max(Threshold, 0.85), out end, out score))
        {
            bool confirmed = _pendingJump >= 0 && Math.Abs(end - _pendingJump) <= 12;
            _pendingJump = end;
            if (confirmed) { _pendingJump = -1; return MoveTo(end, score); }
        }
        return false;
    }

    private bool MoveTo(int end, double score)
    {
        LastScore = score;
        int next = end + 1;
        if (next == Position) return false;
        Position = next;
        return true;
    }

    private bool TryMatch(int from, int to, int minWords, double need, out int bestEnd, out double bestScore)
    {
        bestEnd = -1; bestScore = 0;
        int k = Math.Min(_heard.Count, minWords >= 4 ? 7 : 6);
        if (k < minWords) return false;
        var tail = _heard.GetRange(_heard.Count - k, k);
        double bestDist = double.MaxValue;
        for (int end = from; end <= to; end++)
        {
            double s = Score(tail, end);
            double dist = Math.Abs(end + 1 - Position);
            if (s > bestScore + 1e-9 || (Math.Abs(s - bestScore) < 1e-9 && dist < bestDist)) { bestScore = s; bestEnd = end; bestDist = dist; }
        }
        return bestEnd >= 0 && bestScore >= need;
    }

    /// <summary>Fraction of heard words found, in order, in the script words ending at 'end'.</summary>
    private double Score(List<string> heard, int end)
    {
        int win = heard.Count + 2, start = Math.Max(0, end - win + 1);
        int n = heard.Count, m = end - start + 1;
        if (!Same(heard[n - 1], _script[end])) return 0;   // must end on what was actually said
        var dp = new int[n + 1, m + 1];
        for (int i = 1; i <= n; i++)
            for (int j = 1; j <= m; j++)
                dp[i, j] = Same(heard[i - 1], _script[start + j - 1]) ? dp[i - 1, j - 1] + 1 : Math.Max(dp[i - 1, j], dp[i, j - 1]);
        return (double)dp[n, m] / n;
    }

    private static bool Same(string a, string b)
    {
        if (a == b) return true;
        if (a.Length < 3 || b.Length < 3) return false;
        return Lev(a, b) <= Math.Max(1, Math.Min(a.Length, b.Length) / 4);
    }

    private static int Lev(string a, string b)
    {
        var prev = new int[b.Length + 1]; var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}

/// <summary>
/// Offline Whisper speech-to-text (whisper.cpp, base.en) on any audio feed, aligned to the script.
/// Audio is kept in a rolling 16 kHz buffer; while the presenter is talking, the last few seconds are
/// transcribed about every 0.7 s with the upcoming script as a prompt, and the words are matched.
/// </summary>
public sealed class SpeechFollower : IDisposable
{
    public static string ModelPath => Path.Combine(AppContext.BaseDirectory, "Models", "ggml-base.en.bin");
    public static bool Available => File.Exists(ModelPath);
    /// <summary>whisper.cpp's native loader can't handle paths over Windows' 260-char limit (and crashes on retry).</summary>
    public static bool PathTooLong => Path.Combine(AppContext.BaseDirectory, "runtimes", "vulkan", "win-x64", "ggml-vulkan-whisper.dll").Length >= 250;

    /// <summary>What Whisper runs on: "GPU · NVIDIA GeForce RTX 3060", or "CPU" (no Vulkan driver / no graphics chip).</summary>
    public static string Device { get; private set; } = "";
    private static string _gpuName = ""; private static bool _gpuInUse;
    private static readonly Regex GpuLine = new(@"ggml_vulkan:\s*\d+\s*=\s*([^(|]+)", RegexOptions.Compiled);

    static SpeechFollower()
    {
        // GPU first (Vulkan works on any NVIDIA/AMD/Intel driver, nothing extra to install); CPU if that can't load.
        // On laptops with two graphics chips, whisper.cpp picks the dedicated (NVIDIA) one.
        Whisper.net.LibraryLoader.RuntimeOptions.RuntimeLibraryOrder = [Whisper.net.LibraryLoader.RuntimeLibrary.Vulkan, Whisper.net.LibraryLoader.RuntimeLibrary.Cpu];
    }

    private static void Watch(string msg)
    {
        var m = GpuLine.Match(msg);
        if (m.Success && _gpuName == "") _gpuName = m.Groups[1].Value.Trim();
        if (msg.Contains("using Vulkan", StringComparison.OrdinalIgnoreCase)) _gpuInUse = true;
    }

    private const int Rate = 16000, MaxWindow = Rate * 5, MinWindow = Rate * 3 / 2, Ring = Rate * 8;
    private readonly float[] _ring = new float[Ring];
    private long _written;                      // total samples ever written
    private readonly object _audioGate = new();
    private double _resamplePos; private float _lastSample;

    private readonly ScriptAligner _aligner = new();
    private readonly object _gate = new();
    private string[] _scriptWords = Array.Empty<string>();
    private readonly Thread _worker;
    private volatile bool _run = true;
    private long _lastProcessedAt;

    private static IDisposable? _logReg;
    public Func<bool>? SpeakingProbe;
    public event Action<int>? PositionChanged;
    public event Action<string, double>? Heard;
    public string LastError { get; private set; } = "";
    public double LastLatency { get; private set; }
    private double _avgLatency;
    public int Windows; public double LatencySum, LatencyMax;   // diagnostics

    public double Threshold { get => _aligner.Threshold; set => _aligner.Threshold = value; }
    public int Position => _aligner.Position;
    public int WordCount => _aligner.Count;
    public string LastHeard => _aligner.LastHeard;
    public double LastScore => _aligner.LastScore;

    public SpeechFollower()
    {
        if (!Available) throw new FileNotFoundException("Whisper model missing", ModelPath);
        if (PathTooLong) throw new InvalidOperationException("Prompt+ is installed in a folder path that is too long for Whisper; reinstall to the default location");
        _worker = new Thread(Work, 16 * 1024 * 1024) { IsBackground = true, Name = "Whisper", Priority = ThreadPriority.Normal };
        _worker.Start();
    }

    public void SetScript(IReadOnlyList<ScriptToken> tokens)
    {
        lock (_gate) { _aligner.SetScript(tokens.Select(t => t.Norm)); _scriptWords = tokens.Select(t => t.Norm).ToArray(); }
    }

    public void Resync(int wordIndex) { lock (_gate) _aligner.Reset(wordIndex); }

    /// <summary>Push mono float audio at any sample rate (resampled to 16 kHz).</summary>
    public void Push(ReadOnlySpan<float> mono, int rate)
    {
        if (rate <= 0 || mono.Length == 0) return;
        double step = rate / (double)Rate;
        lock (_audioGate)
        {
            double p = _resamplePos;
            while (p < mono.Length - 1)
            {
                int i = (int)p; double f = p - i;
                float a = i < 0 ? _lastSample : mono[i], b = mono[i + 1];
                _ring[_written % Ring] = (float)(a + (b - a) * f);
                _written++;
                p += step;
            }
            _resamplePos = p - mono.Length;
            _lastSample = mono[^1];
        }
    }

    private float[] Window(int samples)
    {
        lock (_audioGate)
        {
            samples = (int)Math.Min(samples, Math.Min(_written, Ring));
            var w = new float[samples];
            long start = _written - samples;
            for (int i = 0; i < samples; i++) w[i] = _ring[(start + i) % Ring];
            return w;
        }
    }

    private static readonly Regex NonSpeech = new(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪", RegexOptions.Compiled);
    private static readonly Regex WordRx = new(@"[\p{L}\p{N}']+", RegexOptions.Compiled);

    private void Work()
    {
        WhisperFactory? factory = null;
        // whisper.cpp logs to stderr by default; a windowed app has none and the C runtime aborts
        // the process on the first write (0xC0000409). Route its log through our own logger instead.
        _logReg ??= Whisper.net.Logger.LogProvider.AddLogger((lvl, msg) => { Watch(msg ?? ""); if (lvl == Whisper.net.Logger.WhisperLogLevel.Error) Log.Write("whisper.cpp", msg?.Trim() ?? ""); else Trace(msg?.Trim() ?? ""); });
        CrtStdio.EnsureValid();
        Trace("loading model " + ModelPath);
        try { factory = WhisperFactory.FromPath(ModelPath); Trace("model loaded: " + WhisperFactory.GetRuntimeInfo()); }
        catch (Exception ex) { LastError = "Whisper failed to load: " + ex.Message; Log.Write("Whisper", ex); return; }
        bool gpu = Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary == Whisper.net.LibraryLoader.RuntimeLibrary.Vulkan && (_gpuInUse || _gpuName != "");
        Device = gpu ? "GPU" + (_gpuName != "" ? " · " + _gpuName : "") : "CPU";
        Log.Write("Whisper", $"running on {Device} (runtime {Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary})");
        var lastSpeech = DateTime.MinValue;
        // at most 4 cores: on the CPU it must leave room for PowerPoint, NDI and the rest of the show
        int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        WhisperProcessor? proc = null; int procPromptPos = int.MinValue;
        // warm up once so the first real window isn't slow
        try
        {
            using var warm = factory.CreateBuilder().WithLanguage("en").WithThreads(threads).WithNoContext().WithSingleSegment().WithAudioContextSize(192).Build();
            ProcessSync(warm, new float[Rate * 2]);
        }
        catch (Exception ex) { Log.Write("WhisperWarmup", ex); }
        try
        {
            while (_run)
            {
                Thread.Sleep(60);
                if (SpeakingProbe?.Invoke() ?? true) lastSpeech = DateTime.UtcNow;
                long written; lock (_audioGate) written = _written;
                bool recentSpeech = (DateTime.UtcNow - lastSpeech).TotalSeconds < 1.0;
                // every 0.7 s of new audio, or longer when a pass is slow (rest at least a third of the time, never back to back)
                // (averaged, and capped at 2 s so one odd slow pass doesn't stall following)
                double gap = Math.Clamp(_avgLatency * 1.5, 0.7, 2.0);
                if (!recentSpeech || written - _lastProcessedAt < Rate * gap || written < MinWindow) continue;
                _lastProcessedAt = written;

                var audio = Window(MaxWindow);
                string prompt;
                lock (_gate)
                {
                    // prompt with words ALREADY spoken (not upcoming ones): an upcoming-text prompt can be
                    // echoed back on quiet audio, which would match the script and move the text on nothing
                    int to = _aligner.Position, from = Math.Max(0, to - 30);
                    prompt = string.Join(' ', _scriptWords.Skip(from).Take(to - from));
                }
                var sw = Stopwatch.StartNew();
                var text = new StringBuilder();
                try
                {
                    // one processor (its ~200 MB of working buffers) is reused; it's only rebuilt when the
                    // prompt (recently spoken words) has moved on, or the window length band changes
                    int actx = Environment.GetEnvironmentVariable("PROMPTPLUS_AUDIOCTX") is { } ctx && int.TryParse(ctx, out var v) ? v : 320;   // covers the 5 s window
                    int promptPos; lock (_gate) promptPos = _aligner.Position;
                    // building a processor costs ~3 s, so build once (no prompt) and reuse it for every window
                    if (proc == null)
                    {
                        proc?.Dispose();
                        var b = factory.CreateBuilder().WithLanguage("en").WithThreads(threads).WithNoContext().WithSingleSegment();
                        if (actx > 0) b = b.WithAudioContextSize(actx);
                        proc = b.Build();
                        procPromptPos = promptPos;
                        Trace($"built processor (prompt {prompt.Length} chars)");
                    }
                    foreach (var seg in ProcessSync(proc!, audio)) text.Append(seg).Append(' ');
                }
                catch (Exception ex) { LastError = ex.Message; Log.Write("WhisperRun", ex); continue; }
                Trace($"done in {sw.Elapsed.TotalSeconds:0.00}s: {text}");
                LastLatency = sw.Elapsed.TotalSeconds; _avgLatency = _avgLatency * 0.7 + LastLatency * 0.3; Windows++; LatencySum += LastLatency; LatencyMax = Math.Max(LatencyMax, LastLatency);

                var clean = NonSpeech.Replace(text.ToString(), " ");
                var words = WordRx.Matches(clean).Select(m => m.Value).ToList();
                if (words.Count == 0) continue;

                lock (_gate)
                {
                    bool moved = _aligner.SetHeard(words);
                    Heard?.Invoke(_aligner.LastHeard, _aligner.LastScore);
                    if (moved) PositionChanged?.Invoke(Math.Max(0, _aligner.Position - 1));
                }
            }
        }
        finally { proc?.Dispose(); factory?.Dispose(); }
    }

    private static IEnumerable<string> ProcessSync(WhisperProcessor proc, float[] audio)
    {
        var list = new List<string>();
        var t = Task.Run(async () => { await foreach (var s in proc.ProcessAsync(audio)) list.Add(s.Text); });
        t.Wait();
        return list;
    }

    private static void Trace(string s) { if (Environment.GetEnvironmentVariable("PROMPTPLUS_TRACE") == "1") Log.Write("Whisper", s); }

    public void Dispose()
    {
        _run = false;
        _worker.Join(3000);
    }
}

/// <summary>
/// A windowed (WinExe) app has no stdout/stderr. Native libraries that printf to them make the C runtime
/// raise an invalid-parameter fast-fail (0xC0000409) and kill the process. Point both at NUL once.
/// </summary>
internal static class CrtStdio
{
    [System.Runtime.InteropServices.DllImport("ucrtbase.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern IntPtr __acrt_iob_func(uint index);
    [System.Runtime.InteropServices.DllImport("ucrtbase.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl, CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern IntPtr freopen(string path, string mode, IntPtr stream);
    private static bool _done;
    public static void EnsureValid()
    {
        if (_done) return;
        _done = true;
        try { freopen("NUL", "w", __acrt_iob_func(1)); freopen("NUL", "w", __acrt_iob_func(2)); }
        catch (Exception ex) { Log.Write("CrtStdio", ex); }
    }
}
