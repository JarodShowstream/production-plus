using System.Diagnostics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace InterpretPlus;

public sealed class TranscriptEntry
{
    public int Id { get; init; }
    public TimeSpan Start { get; init; }
    public TimeSpan End { get; init; }
    public string Lang { get; init; } = "en";
    public string Text { get; init; } = "";
    public string Translation { get; init; } = "";
    public double DelaySec { get; init; }
    public string Timing { get; init; } = "";
}

/// <summary>
/// Floor → passthrough + translation → EN and FR channels, with a solo bus.
///   EN channel: the floor when it's English (live, after the lookahead) + French segments spoken in English.
///   FR channel: the floor when it's French + English segments spoken in French.
/// Speech is cut into segments by a simple voice detector; each segment's language is probed after ~1 s so the
/// passthrough switches in time (the lookahead delay covers the probe). Unknown / ambiguous = English.
/// Only the floor is ever sent to the engine, so the interpreter channels are never translated.
/// </summary>
public sealed class Pipeline : IDisposable
{
    const int R = FloorInput.Rate;
    readonly Settings _s;
    readonly IEngine _engine;
    readonly Dictionary<string, string> _glossary;

    // outputs
    public sealed class Channel
    {
        public required string Lang;
        public readonly BufferedWaveProvider Pass = new(WaveFormat.CreateIeeeFloatWaveFormat(R, 2)) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(4), ReadFully = true };
        public readonly ClipQueue Voice = new();
        public Meter Out = null!;
        public IWavePlayer? Player;
        public float Gain;   // passthrough gate, smoothed
    }
    public readonly Channel En = new() { Lang = "en" }, Fr = new() { Lang = "fr" };
    public readonly Meter FloorMeter;
    readonly BufferedWaveProvider _floorTap = new(WaveFormat.CreateIeeeFloatWaveFormat(R, 2)) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };
    readonly BufferedWaveProvider _enTap = new(WaveFormat.CreateIeeeFloatWaveFormat(R, 2)) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };
    readonly BufferedWaveProvider _frTap = new(WaveFormat.CreateIeeeFloatWaveFormat(R, 2)) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };
    IWavePlayer? _soloPlayer;
    public volatile bool SoloFloor, SoloEn = true, SoloFr, SoloSplit;
    public float SoloPeakL, SoloPeakR;

    // floor timeline (in 48 kHz frames)
    long _now;
    readonly float[] _ring;
    readonly int _ringFrames;
    readonly int _delay;

    // voice detection on 16 kHz mono
    readonly List<short> _seg = new();
    readonly short[] _preroll = new short[16000 / 5]; int _preHead; bool _preFull;
    bool _inSpeech; int _silenceMs, _speechMs; double _noise = 0.003;
    long _segStart; int _segId;
    readonly Dictionary<int, (long start, long end, string lang, bool probed, DateTime endWall)> _segs = new();
    readonly object _gate = new();
    float _decimAcc; int _decimN;
    readonly Stopwatch _clock = Stopwatch.StartNew();

    public event Action<TranscriptEntry>? Transcript;
    public event Action<string>? Status;
    public double LastDelay, AvgDelay; int _delayCount;

    public Pipeline(Settings s, IEngine engine)
    {
        _s = s; _engine = engine; _glossary = s.GlossaryMap();
        _delay = (int)(Math.Clamp(s.LookaheadSec, 0, 4) * R);
        _ringFrames = R * 10; _ring = new float[_ringFrames * 2];
        FloorMeter = new Meter(new SilenceProvider(WaveFormat.CreateIeeeFloatWaveFormat(R, 2)).ToSampleProvider());
        foreach (var c in new[] { En, Fr })
        {
            var mix = new MixingSampleProvider(new ISampleProvider[] { c.Pass.ToSampleProvider(), c.Voice }) { ReadFully = true };
            var tap = c == En ? _enTap : _frTap;
            c.Out = new Meter(mix) { Tap = (b, o, n) => AddTap(tap, b, o, n) };
        }
        _engine.ProbeResult += OnProbe;
        _engine.SegmentDone += OnSegment;
    }

    static void AddTap(BufferedWaveProvider tap, float[] b, int o, int n)
    {
        var bytes = new byte[n * 4]; Buffer.BlockCopy(b, o * 4, bytes, 0, bytes.Length); tap.AddSamples(bytes, 0, bytes.Length);
    }

    public void Start(FloorInput input)
    {
        En.Player = Devices.Open(_s.OutEn, En.Out);
        Fr.Player = Devices.Open(_s.OutFr, Fr.Out);
        _soloPlayer = Devices.Open(_s.OutSolo, new SoloMix(this));
        input.Audio += OnFloor;
    }

    /// <summary>Feed floor audio directly (tests).</summary>
    public void Feed(float[] buf, int frames) => OnFloor(buf, frames);

    // ------------------------------------------------------------------ floor in
    void OnFloor(float[] buf, int frames)
    {
        float peak = 0;
        for (int i = 0; i < frames; i++)
        {
            float l = buf[i * 2], r = buf[i * 2 + 1];
            long t = _now + i;
            int ri = (int)(t % _ringFrames) * 2;
            _ring[ri] = l; _ring[ri + 1] = r;
            peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
            // 48 kHz → 16 kHz mono (box filter) for the voice detector and the engine
            _decimAcc += (l + r) * 0.5f; _decimN++;
            if (_decimN == 3) { Feed16k((short)Math.Clamp(_decimAcc / 3 * 32767, -32768, 32767)); _decimAcc = 0; _decimN = 0; }
        }
        FloorMeter.Peak = Math.Max(peak, FloorMeter.Peak * 0.85f);
        AddTap(_floorTap, buf, 0, frames * 2);
        _now += frames;
        EmitPassthrough(frames);
    }

    /// <summary>The floor from `lookahead` ago, gated by language, into each channel.</summary>
    void EmitPassthrough(int frames)
    {
        long from = _now - frames - _delay;
        var en = new float[frames * 2]; var fr = new float[frames * 2];
        float duckEn = En.Voice.Speaking ? (float)_s.DuckUnderVoice : 1f, duckFr = Fr.Voice.Speaking ? (float)_s.DuckUnderVoice : 1f;
        float step = 1f / (R * 0.008f);   // 8 ms ramps
        for (int i = 0; i < frames; i++)
        {
            long t = from + i;
            if (t < 0) continue;
            string lang = LangAt(t);
            float tEn = lang == "fr" ? 0f : duckEn, tFr = lang == "fr" ? duckFr : 0f;
            En.Gain += Math.Clamp(tEn - En.Gain, -step, step);
            Fr.Gain += Math.Clamp(tFr - Fr.Gain, -step, step);
            int ri = (int)(t % _ringFrames) * 2;
            en[i * 2] = _ring[ri] * En.Gain; en[i * 2 + 1] = _ring[ri + 1] * En.Gain;
            fr[i * 2] = _ring[ri] * Fr.Gain; fr[i * 2 + 1] = _ring[ri + 1] * Fr.Gain;
        }
        AddTap(En.Pass, en, 0, en.Length); AddTap(Fr.Pass, fr, 0, fr.Length);
    }

    string _lastLang = "en"; long _lastLangT = -1;
    string LangAt(long t)
    {
        lock (_gate)
        {
            if (t == _lastLangT + 1 && _segs.Count == 0) return _lastLang;
            foreach (var s in _segs.Values)
                if (t >= s.start && (s.end == 0 || t <= s.end + R / 4)) { _lastLangT = t; return _lastLang = s.lang; }
        }
        _lastLangT = t; return _lastLang = "en";
    }

    // ------------------------------------------------------------------ voice detection → segments
    int _frameN; double _frameEnergy;
    readonly short[] _frame = new short[320];   // 20 ms at 16 kHz
    void Feed16k(short v)
    {
        _frame[_frameN++] = v; _frameEnergy += (double)v * v;
        if (_frameN < _frame.Length) return;
        double rms = Math.Sqrt(_frameEnergy / _frame.Length) / 32768.0;
        _frameN = 0; _frameEnergy = 0;
        bool voice = rms > Math.Max(0.006, _noise * 3.0);
        if (!voice) _noise = _noise * 0.995 + rms * 0.005;
        long frameEnd48 = _now;   // approximately: this 20 ms frame just arrived
        if (!_inSpeech)
        {
            foreach (var s in _frame) { _preroll[_preHead] = s; _preHead = (_preHead + 1) % _preroll.Length; if (_preHead == 0) _preFull = true; }
            if (!voice) return;
            _inSpeech = true; _speechMs = 0; _silenceMs = 0; _seg.Clear();
            // pre-roll so the first syllable isn't clipped
            int n = _preFull ? _preroll.Length : _preHead;
            for (int i = 0; i < n; i++) _seg.Add(_preroll[(_preHead - n + i + _preroll.Length) % _preroll.Length]);
            _segId++;
            _segStart = Math.Max(0, frameEnd48 - (long)(n / 16000.0 * R) - R / 50);
            lock (_gate) _segs[_segId] = (_segStart, 0, "en", false, default);
            return;
        }
        _seg.AddRange(_frame);
        _speechMs += 20;
        _silenceMs = voice ? 0 : _silenceMs + 20;
        var cur = _segs[_segId];
        if (!cur.probed && _seg.Count >= 16000 * 1.1)
        {
            lock (_gate) _segs[_segId] = cur with { probed = true };
            _engine.Probe(_segId, _seg.ToArray());
        }
        if (_silenceMs >= 450 || _speechMs >= 9000) EndSegment(frameEnd48);
    }

    void EndSegment(long end48)
    {
        _inSpeech = false;
        var pcm = _seg.ToArray(); _seg.Clear();
        int id = _segId;
        lock (_gate) { var s = _segs[id]; _segs[id] = s with { end = end48, endWall = DateTime.UtcNow }; }
        Status?.Invoke($"segment {id}: {pcm.Length / 16000.0:0.0}s at {end48 / (double)R:0.0}s");
        if (pcm.Length < 16000 * 0.35) return;   // a cough, a click
        if (Environment.GetEnvironmentVariable("INTERPRET_DUMP") is { Length: > 0 } dump)
            using (var w = new NAudio.Wave.WaveFileWriter(Path.Combine(dump, $"seg{id:00}.wav"), new NAudio.Wave.WaveFormat(16000, 16, 1))) w.WriteSamples(pcm, 0, pcm.Length);
        _engine.Segment(id, pcm, _glossary);
        // forget old segments
        lock (_gate) foreach (var k in _segs.Keys.Where(k => k < id - 30).ToList()) _segs.Remove(k);
    }

    void OnProbe(int id, string lang, double p)
    {
        lock (_gate) if (_segs.TryGetValue(id, out var s)) _segs[id] = s with { lang = lang };
    }

    void OnSegment(SegmentResult r)
    {
        (long start, long end, string lang, bool probed, DateTime endWall) s;
        lock (_gate) { if (!_segs.TryGetValue(r.Id, out s)) s = (0, 0, r.Lang, true, DateTime.UtcNow); }
        double delay = (DateTime.UtcNow - s.endWall).TotalSeconds;
        if (r.Tts.Length > 0)
        {
            var target = r.Lang == "fr" ? En : Fr;            // French speech → English voice, and vice versa
            target.Voice.Enqueue(ToStereo48k(r.Tts, r.TtsRate));
        }
        LastDelay = delay; AvgDelay = (AvgDelay * _delayCount + delay) / (++_delayCount);
        Transcript?.Invoke(new TranscriptEntry
        {
            Id = r.Id, Start = TimeSpan.FromSeconds(s.start / (double)R), End = TimeSpan.FromSeconds(s.end / (double)R),
            Lang = r.Lang, Text = r.Text, Translation = r.Translation, DelaySec = delay, Timing = r.Timing,
        });
    }

    static float[] ToStereo48k(short[] pcm, int rate)
    {
        var mono = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) mono[i] = pcm[i] / 32768f;
        var src = new RawSource(mono, rate);
        var res = new WdlResamplingSampleProvider(src, R);
        var outL = new List<float>((int)((long)mono.Length * R / rate) + 1024);
        var tmp = new float[4096]; int n;
        while ((n = res.Read(tmp, 0, tmp.Length)) > 0) for (int i = 0; i < n; i++) outL.Add(tmp[i]);
        var st = new float[outL.Count * 2];
        for (int i = 0; i < outL.Count; i++) { st[i * 2] = outL[i] * 0.9f; st[i * 2 + 1] = outL[i] * 0.9f; }
        return st;
    }

    sealed class RawSource : ISampleProvider
    {
        readonly float[] _d; int _p;
        public RawSource(float[] d, int rate) { _d = d; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1); }
        public WaveFormat WaveFormat { get; }
        public int Read(float[] buffer, int offset, int count) { int n = Math.Min(count, _d.Length - _p); Array.Copy(_d, _p, buffer, offset, n); _p += n; return n; }
    }

    /// <summary>Headphone bus: the soloed sources mixed, or split (L = floor, R = soloed channel).</summary>
    sealed class SoloMix : ISampleProvider
    {
        readonly Pipeline _p; float[] _a = Array.Empty<float>(), _b = Array.Empty<float>(), _c = Array.Empty<float>();
        public SoloMix(Pipeline p) { _p = p; }
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(R, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            if (_a.Length < count) { _a = new float[count]; _b = new float[count]; _c = new float[count]; }
            var fl = _p._floorTap.ToSampleProvider(); var en = _p._enTap.ToSampleProvider(); var fr = _p._frTap.ToSampleProvider();
            fl.Read(_a, 0, count); en.Read(_b, 0, count); fr.Read(_c, 0, count);
            float pl = 0, pr = 0;
            for (int i = 0; i < count; i += 2)
            {
                float L, Rr;
                if (_p.SoloSplit)
                {
                    float floor = (_a[i] + _a[i + 1]) * 0.5f;
                    float ch = ((_p.SoloEn ? _b[i] + _b[i + 1] : 0) + (_p.SoloFr ? _c[i] + _c[i + 1] : 0)) * 0.5f;
                    L = _p.SoloFloor || !(_p.SoloEn || _p.SoloFr) ? floor : 0; Rr = ch;
                }
                else
                {
                    L = (_p.SoloFloor ? _a[i] : 0) + (_p.SoloEn ? _b[i] : 0) + (_p.SoloFr ? _c[i] : 0);
                    Rr = (_p.SoloFloor ? _a[i + 1] : 0) + (_p.SoloEn ? _b[i + 1] : 0) + (_p.SoloFr ? _c[i + 1] : 0);
                }
                buffer[offset + i] = Math.Clamp(L, -1, 1); buffer[offset + i + 1] = Math.Clamp(Rr, -1, 1);
                pl = Math.Max(pl, Math.Abs(L)); pr = Math.Max(pr, Math.Abs(Rr));
            }
            _p.SoloPeakL = Math.Max(pl, _p.SoloPeakL * 0.85f); _p.SoloPeakR = Math.Max(pr, _p.SoloPeakR * 0.85f);
            return count;
        }
    }

    public void Dispose()
    {
        _engine.ProbeResult -= OnProbe; _engine.SegmentDone -= OnSegment;
        foreach (var p in new[] { En.Player, Fr.Player, _soloPlayer }) { try { p?.Stop(); p?.Dispose(); } catch { } }
    }
}
