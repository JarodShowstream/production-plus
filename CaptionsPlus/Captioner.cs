using System.Diagnostics;
using Whisper.net;

namespace CaptionsPlus;

/// <summary>
/// Listens to every speaker channel, picks who is talking (loudest channel over its gate wins, so mic bleed doesn't
/// caption the same voice twice), cuts the audio into phrases and transcribes them with whisper.cpp (graphics card, or the CPU).
/// Only confirmed words come out: during a phrase it re-reads the growing phrase twice a second and a word is
/// released when the last N readings agree on it (the Confirm slider), or, at the slider's top, only when the phrase
/// ends. One transcription runs at a time, so many channels cost no more CPU than one.
/// </summary>
public sealed class Captioner : IDisposable
{
    public sealed record Source(int Channel, string Label, string Color, double GateDb);   // Channel: 0-based, -1 = mix of all

    public static string ModelPath(string name = "base.en")
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CaptionsPlus", "models", $"ggml-{name}.bin");
        if (File.Exists(local)) return local;
        return Path.Combine(AppContext.BaseDirectory, "Models", $"ggml-{name}.bin");
    }

    /// <summary>Caption words, as soon as they're confirmed: (source index, words).</summary>
    public event Action<int, List<Word>>? Words;
    /// <summary>A phrase finished (the speaker paused).</summary>
    public event Action<int>? PhraseEnded;
    public event Action<string>? Status;

    // stats
    public int Decodes; public double DecodeSec, AudioSec, LastLatency, MaxLatency;
    public float[] LevelsDb = Array.Empty<float>();
    public int ActiveSource => _active;
    public bool OnGpu { get; private set; }
    double _lateLogged = -30;

    const int Rate = MultiInput.Rate, Block = MultiInput.Block;
    const double MaxPhraseSec = 8;             // the processor reads up to 8.96 s (audio context 448): short phrases keep every reading quick
    const double MaxBehindSec = 6;             // live captions: speech still waiting after this long is skipped, not shown late
    readonly Settings _s;
    readonly Source[] _src;
    readonly TextRules _rules;
    readonly int _passes;                      // readings that must agree; 0 = phrase end only
    readonly Stopwatch _clock = Stopwatch.StartNew();

    // phrase detection (input thread)
    readonly Queue<float[]>[] _preroll;
    readonly int[] _above;
    int _active = -1, _phraseId, _silent, _speechBlocks, _sinceDecode, _otherLouder;
    readonly List<float> _buf = new();
    bool _continues;                           // this phrase is the rest of a long one that was cut

    // transcription (worker thread)
    sealed record Job(int Phrase, int Source, float[] Audio, bool Final, double SpeechSec, double AudioEnd, bool Continues);
    readonly object _q = new();
    readonly List<Job> _jobs = new();
    readonly AutoResetEvent _wake = new(false);
    Thread? _worker;
    volatile bool _run = true;
    WhisperFactory? _factory;
    WhisperProcessor? _proc;

    sealed class PhraseState { public readonly List<List<Word>> Hyps = new(); public readonly List<Word> Raw = new(); public int Used; public bool Any; }
    readonly Dictionary<int, PhraseState> _phrases = new();
    List<Word> _lastRaw = new();               // words released from the phrase before

    public Captioner(Settings s, IReadOnlyList<Source> sources)
    {
        _s = s; _src = sources.ToArray();
        _rules = new TextRules(s);
        _passes = s.Confirm >= 4 ? 0 : s.Confirm + 1;
        _preroll = _src.Select(_ => new Queue<float[]>()).ToArray();
        _above = new int[_src.Length];
        LevelsDb = new float[_src.Length];
    }

    /// <summary>Loads the model and warms it up (a few seconds). Call before feeding audio.</summary>
    public Task Start(string modelPath) => Task.Run(() =>
    {
        CrtStdio.EnsureValid();
        Whisper.net.Logger.LogProvider.AddLogger((lvl, msg) => { if (lvl == Whisper.net.Logger.WhisperLogLevel.Error) Log.Write("whisper.cpp", msg?.Trim() ?? ""); if (msg?.Contains("using Vulkan", StringComparison.OrdinalIgnoreCase) == true) OnGpu = true; });
        if (!File.Exists(modelPath)) throw new FileNotFoundException("The speech model is missing: " + modelPath);
        Status?.Invoke("Loading the speech model…");
        // Vulkan works on any graphics card; a PC without one falls back to the CPU
        Whisper.net.LibraryLoader.RuntimeOptions.RuntimeLibraryOrder = [Whisper.net.LibraryLoader.RuntimeLibrary.Vulkan, Whisper.net.LibraryLoader.RuntimeLibrary.Cpu];
        _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = _s.Gpu });
        _proc = _factory.CreateBuilder().WithLanguage("en").WithThreads(Math.Clamp(_s.Threads, 1, 16))
            .WithNoContext().WithSingleSegment().WithAudioContextSize(448).WithTemperature(0).WithTemperatureInc(0).Build();
        Run(new float[Rate * 2]);     // warm-up
        _worker = new Thread(Work) { IsBackground = true, Name = "Captions+ whisper" };
        _worker.Start();
        Status?.Invoke("Listening");
    });

    // ------------------------------------------------------------ input thread: who is talking, phrase cutting

    static float Db(float[] x) { double s = 0; foreach (var v in x) s += v * v; return (float)(10 * Math.Log10(s / x.Length + 1e-12)); }

    public void Feed(float[][] channels)
    {
        // each source's 20 ms block
        var blocks = new float[_src.Length][];
        for (int i = 0; i < _src.Length; i++)
        {
            int c = _src[i].Channel;
            if (c >= 0 && c < channels.Length) blocks[i] = channels[c];
            else
            {
                var mix = new float[Block];
                foreach (var ch in channels) for (int k = 0; k < Block; k++) mix[k] += ch[k] / channels.Length;
                blocks[i] = mix;
            }
            LevelsDb[i] = Db(blocks[i]);
            _above[i] = LevelsDb[i] > _src[i].GateDb ? _above[i] + 1 : 0;
            _preroll[i].Enqueue(blocks[i]);
            while (_preroll[i].Count > 15) _preroll[i].Dequeue();       // 300 ms before the gate opened
        }

        if (_active < 0)
        {
            // start a phrase on the loudest channel that's been over its gate for 60 ms
            int best = -1;
            for (int i = 0; i < _src.Length; i++) if (_above[i] >= 3 && (best < 0 || LevelsDb[i] > LevelsDb[best])) best = i;
            if (best >= 0) Begin(best);
            return;
        }

        _buf.AddRange(blocks[_active]);
        if (LevelsDb[_active] > _src[_active].GateDb) { _silent = 0; _speechBlocks++; } else _silent++;

        // someone else clearly took over while the current speaker is quiet
        int other = -1;
        for (int i = 0; i < _src.Length; i++)
            if (i != _active && _above[i] > 0 && LevelsDb[i] > LevelsDb[_active] + 6 && (other < 0 || LevelsDb[i] > LevelsDb[other])) other = i;
        _otherLouder = other >= 0 ? _otherLouder + 1 : 0;

        if (_silent * 0.02 >= _s.PauseSec) { End(); return; }
        if (other >= 0 && _otherLouder >= 15 && _silent >= 5) { End(); Begin(other); return; }
        if (_buf.Count >= MaxPhraseSec * Rate) { Split(); return; }

        if (_passes > 0 && (_sinceDecode += Block) >= Rate / 2 && _speechBlocks * 0.02 >= 0.5)
        {
            _sinceDecode = 0;
            Enqueue(new Job(_phraseId, _active, _buf.ToArray(), false, _speechBlocks * 0.02, _clock.Elapsed.TotalSeconds, _continues));
        }
    }

    void Begin(int src)
    {
        _active = src; _phraseId++; _silent = 0; _speechBlocks = 0; _sinceDecode = 0; _otherLouder = 0; _continues = false;
        _buf.Clear();
        foreach (var b in _preroll[src]) _buf.AddRange(b);
    }

    void End()
    {
        if (_active < 0) return;
        // keep 200 ms of the pause, drop the rest
        int keep = Math.Max(0, _buf.Count - Math.Max(0, (_silent - 10) * Block));
        var audio = _buf.GetRange(0, keep).ToArray();
        if (_speechBlocks >= 10) Enqueue(new Job(_phraseId, _active, audio, true, _speechBlocks * 0.02, _clock.Elapsed.TotalSeconds, _continues));
        else Enqueue(new Job(_phraseId, _active, Array.Empty<float>(), true, 0, _clock.Elapsed.TotalSeconds, _continues));   // too short: just close it
        _active = -1; _buf.Clear();
    }

    /// <summary>A long phrase without a pause: cut at the quietest 200 ms in its last 3 s, carry on with the rest.</summary>
    void Split()
    {
        int win = Rate / 5, from = Math.Max(0, _buf.Count - 3 * Rate), cut = _buf.Count;
        double best = double.MaxValue;
        for (int p = from; p + win <= _buf.Count; p += Block)
        {
            double e = 0; for (int k = p; k < p + win; k++) e += _buf[k] * _buf[k];
            if (e < best) { best = e; cut = p + win / 2; }
        }
        var first = _buf.GetRange(0, cut).ToArray();
        var rest = _buf.GetRange(cut, _buf.Count - cut).ToArray();
        int src = _active;
        Enqueue(new Job(_phraseId, src, first, true, _speechBlocks * 0.02, _clock.Elapsed.TotalSeconds, _continues));
        _continues = true;
        _active = src; _phraseId++; _silent = 0; _speechBlocks = rest.Length / Block; _sinceDecode = 0;
        _buf.Clear(); _buf.AddRange(rest);
    }

    void Enqueue(Job j)
    {
        lock (_q)
        {
            // only the newest reading of a phrase matters; finals are always kept, in order
            if (!j.Final) _jobs.RemoveAll(x => !x.Final && x.Phrase == j.Phrase);
            _jobs.Add(j);
        }
        _wake.Set();
    }

    // ------------------------------------------------------------ worker thread: transcribe, confirm, release

    void Work()
    {
        while (_run)
        {
            Job? j = null;
            lock (_q) if (_jobs.Count > 0) { j = _jobs[0]; _jobs.RemoveAt(0); }
            if (j == null) { _wake.WaitOne(200); continue; }
            try { Handle(j); } catch (Exception ex) { Log.Write("Captioner", ex); Status?.Invoke("Speech engine error: " + ex.Message); }
        }
    }

    void Handle(Job j)
    {
        if (!_phrases.TryGetValue(j.Phrase, out var ph)) _phrases[j.Phrase] = ph = new PhraseState();
        if (j.Final && j.Audio.Length == 0) { Close(j, ph); return; }
        double behind = _clock.Elapsed.TotalSeconds - j.AudioEnd;
        if (behind > MaxBehindSec)
        {
            if (j.Final) { Log.Write("Captioner", $"PC too busy: {j.Audio.Length / (double)Rate:0.0} s of speech skipped, it was {behind:0.0} s late"); Close(j, ph); }
            return;
        }
        // an interim reading that's already stale (its phrase has ended and the final is queued) isn't worth the CPU
        if (!j.Final) lock (_q) if (_jobs.Any(x => x.Final && x.Phrase == j.Phrase)) return;

        var sw = Stopwatch.StartNew();
        var text = Run(j.Audio);
        double took = sw.Elapsed.TotalSeconds;
        Decodes++; DecodeSec += took; AudioSec += j.Audio.Length / (double)Rate;
        var tokens = DropLoop(_rules.Tokens(text));
        if (j.Continues) tokens = DropOverlap(_lastRaw, tokens);

        if (j.Final)
        {
            if (!ph.Any && TextRules.IsHallucination(text, j.SpeechSec)) { Close(j, ph); return; }
            // keep what's already out; the final reading supplies the rest
            ph.Raw.AddRange(tokens.Skip(After(tokens, ph.Raw)));
            Release(j, ph, true);
            Close(j, ph);
            return;
        }

        if (j.SpeechSec < 0.9) return;       // a short noise: wait for the final reading's hallucination check
        ph.Hyps.Add(tokens);
        if (ph.Hyps.Count < _passes) return;
        var last = ph.Hyps.Skip(ph.Hyps.Count - _passes).ToList();
        // compare only what follows the words already out, so a reading that changes its mind about an early word can't hold up the rest
        var next = last.Select(h => h.Skip(After(h, ph.Raw)).ToList()).ToList();
        int agree = 0, min = next.Min(h => h.Count);
        while (agree < min && next.All(h => Same(h[agree], next[0][agree]))) agree++;
        agree = Math.Min(agree, min - 1);    // the newest word may be cut off mid-word
        if (agree > 0)
        {
            ph.Raw.AddRange(next[^1].Take(agree));
            Release(j, ph, false);
        }
    }

    /// <summary>Whisper sometimes loops and writes a sentence of the phrase again at its end: drop a repeat of 5 words or more.</summary>
    public static List<Word> DropLoop(List<Word> t)
    {
        for (int k = t.Count / 2; k >= 5; k--)
            for (int at = 0; at + 2 * k <= t.Count; at++)
                if (Enumerable.Range(0, k).All(i => Same(t[at + i], t[t.Count - k + i]))) return t.GetRange(0, t.Count - k);
        return t;
    }

    /// <summary>A cut phrase may already have shown words from after the cut: drop them from the start of the next one (a half word may come before them).</summary>
    public static List<Word> DropOverlap(List<Word> before, List<Word> t)
    {
        for (int k = Math.Min(12, Math.Min(before.Count, t.Count)); k >= 1; k--)
            for (int skip = 0; skip <= (k > 1 ? 1 : 0) && skip + k <= t.Count; skip++)
                if (Enumerable.Range(0, k).All(i => Same(before[before.Count - k + i], t[skip + i]))) return t.GetRange(skip + k, t.Count - skip - k);
        return t;
    }

    /// <summary>Where a reading continues after the words already released: after the same last words, up to 3 places off; else by count.</summary>
    static int After(List<Word> reading, List<Word> released)
    {
        int n = released.Count;
        for (int k = Math.Min(3, n); k >= 2; k--)
            foreach (int d in new[] { 0, -1, 1, -2, 2, -3, 3 })
            {
                int end = n + d;
                if (end >= k && end <= reading.Count && Enumerable.Range(1, k).All(i => Same(reading[end - i], released[n - i]))) return end;
            }
        return Math.Min(n, reading.Count);
    }

    static bool Same(Word a, Word b) => a.IsTag == b.IsTag && TextRules.Key(a.Text) == TextRules.Key(b.Text) && (a.Text.Length == 0 || b.Text.Length == 0 || a.Text[0] == b.Text[0] || char.ToLower(a.Text[0]) == char.ToLower(b.Text[0]));

    void Release(Job j, PhraseState ph, bool final)
    {
        var (words, used) = _rules.Apply(ph.Raw, ph.Used, final);
        ph.Used = used;
        if (words.Count == 0) return;
        ph.Any = true;
        LastLatency = _clock.Elapsed.TotalSeconds - j.AudioEnd;
        MaxLatency = Math.Max(MaxLatency, LastLatency);
        if (LastLatency > 2 && _clock.Elapsed.TotalSeconds - _lateLogged > 30) { _lateLogged = _clock.Elapsed.TotalSeconds; Log.Write("Captioner", $"captions {LastLatency:0.0} s late (PC busy)"); }
        Words?.Invoke(j.Source, words);
    }

    void Close(Job j, PhraseState ph)
    {
        _phrases.Remove(j.Phrase); _lastRaw = ph.Raw;
        if (ph.Any) PhraseEnded?.Invoke(j.Source);
    }

    string Run(float[] audio)
    {
        if (audio.Length < Rate + Rate / 10) Array.Resize(ref audio, Rate + Rate / 10);     // whisper.cpp wants at least 1 s
        if (audio.Length > (int)(8.9 * Rate)) audio = audio[..(int)(8.9 * Rate)];
        var sb = new System.Text.StringBuilder();
        Task.Run(async () => { await foreach (var seg in _proc!.ProcessAsync(audio)) sb.Append(seg.Text).Append(' '); }).Wait();
        return sb.ToString().Trim();
    }

    public void Dispose()
    {
        _run = false; _wake.Set();
        _worker?.Join(5000);
        try { _proc?.Dispose(); _factory?.Dispose(); } catch { }
    }
}
