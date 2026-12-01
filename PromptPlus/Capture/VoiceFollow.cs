using NAudio.CoreAudioApi;
using NAudio.Wave;
using PptNdi.Ndi;
using PptNdi.Outputs;

namespace PptNdi.Capture;

/// <summary>
/// Speech cadence from a mono signal. Voice activity uses an adaptive noise floor with hangover;
/// speaking rate counts syllable nuclei (prominent peaks) in the 300-3000 Hz speech-band envelope.
/// Words/s ~ syllables/s / 1.45.
/// </summary>
public sealed class CadenceAnalyzer
{
    public double SensitivityDb = 10;     // how far above the noise floor counts as speech
    public bool Speaking { get; private set; }
    public double LevelDb { get; private set; } = -90;
    public double SyllablesPerSec { get; private set; } = 3.6;
    public double WordsPerSec => SyllablesPerSec / 1.45;
    public int Tries, Hits; public double RawSum;   // diagnostics (test mode)
    public double Prominence = 6, MinGap = 0.08;   // tuned on TTS at ~100/150/260 wpm

    private const double FrameSec = 0.005;
    private const double Window = 5.0;              // seconds of history for the rate
    private double _acc; private int _accN; private int _frameLen = 240;
    private double _t, _env = -90, _noise = -60, _speechUntil;
    private bool _rising; private double _valley = -90, _max = -90, _maxT, _lastPeak = -1;
    private readonly Queue<double> _peaks = new();
    private readonly Queue<(double t, bool sp)> _frames = new();
    private int _speechFrames;
    // band-pass filter state
    private int _rate;
    private double _hpA, _lpA, _hpY, _hpX, _lpY;

    public void Process(ReadOnlySpan<float> mono, int sampleRate)
    {
        if (sampleRate != _rate)
        {
            _rate = sampleRate;
            double dt = 1.0 / sampleRate;
            double rcHp = 1 / (2 * Math.PI * 300), rcLp = 1 / (2 * Math.PI * 3000);
            _hpA = rcHp / (rcHp + dt); _lpA = dt / (rcLp + dt);
            _frameLen = Math.Max(1, (int)(sampleRate * FrameSec));
        }
        foreach (var x in mono)
        {
            _hpY = _hpA * (_hpY + x - _hpX); _hpX = x;     // high-pass 300 Hz
            _lpY += _lpA * (_hpY - _lpY);                   // low-pass 3 kHz
            _acc += _lpY * _lpY; _accN++;
            if (_accN >= _frameLen) { Frame(Math.Sqrt(_acc / _accN)); _acc = 0; _accN = 0; }
        }
    }

    private void Frame(double rms)
    {
        _t += FrameSec;
        double db = 20 * Math.Log10(rms + 1e-9);
        _env += (db - _env) * (db > _env ? 0.5 : 0.25);          // ~10 ms attack, ~20 ms release
        LevelDb = _env;

        // adaptive noise floor: drops quickly, rises slowly (~1.5 dB/s)
        if (_env < _noise) _noise += (_env - _noise) * 0.15; else _noise += 0.0075;
        _noise = Math.Clamp(_noise, -85, -20);

        double gate = _noise + SensitivityDb;
        if (_env > gate) _speechUntil = _t + 0.45;               // hangover bridges gaps between words
        Speaking = _t < _speechUntil;

        // syllable nuclei: envelope peaks above the gate with enough prominence and spacing
        if (_rising)
        {
            if (_env > _max) { _max = _env; _maxT = _t; }
            else if (_env < _max - Prominence)
            {
                if (_max > gate && _max - _valley >= Prominence && _maxT - _lastPeak >= MinGap) { _peaks.Enqueue(_maxT); _lastPeak = _maxT; Tries++; }
                _rising = false; _valley = _env;
            }
        }
        else
        {
            if (_env < _valley) _valley = _env;
            else if (_env > _valley + Prominence) { _rising = true; _max = _env; _maxT = _t; }
        }

        // rate = peaks / speaking time over the last few seconds
        _frames.Enqueue((_t, Speaking)); if (Speaking) _speechFrames++;
        while (_frames.Count > 0 && _frames.Peek().t < _t - Window) { if (_frames.Dequeue().sp) _speechFrames--; }
        while (_peaks.Count > 0 && _peaks.Peek() < _t - Window) _peaks.Dequeue();
        double speechSec = _speechFrames * FrameSec;
        if (Speaking && speechSec > 1.5)
        {
            double rate = Math.Clamp(_peaks.Count / speechSec, 1.0, 9.0);
            SyllablesPerSec += (rate - SyllablesPerSec) * (FrameSec / 1.2);   // ~1.2 s smoothing
            Hits++; RawSum += rate;
        }
    }
}

/// <summary>Feeds a chosen audio source (NDI from any machine, or a local input) into the cadence analyzer and drives the notes scroll.</summary>
public sealed class VoiceFollow : IDisposable
{
    private readonly PromptOutput _notes;
    private readonly CadenceAnalyzer _an = new();
    private readonly object _gate = new();
    private NdiAudioReceiver? _ndi;
    private WasapiCapture? _wasapi;
    private string _sourceId = "";
    private float[] _mono = Array.Empty<float>();
    private DateTime _lastPush;
    private DateTime _lastAudio;
    private SpeechFollower? _speech;
    private bool _wordMode, _enabled;
    private IReadOnlyList<ScriptToken> _tokens = Array.Empty<ScriptToken>();
    private string _speechError = "";

    public string SourceId => _sourceId;
    public bool Speaking => _an.Speaking;
    public double Wpm => _an.WordsPerSec * 60;
    public double LevelDb => _an.LevelDb;
    public bool HasAudio => (DateTime.UtcNow - _lastAudio).TotalSeconds < 1.5;
    public string Status => _sourceId == "" ? "No audio source selected"
        : _speechError != "" ? _speechError
        : !HasAudio ? $"Waiting for audio from {Label(_sourceId)}"
        : _wordMode && _speech != null
            ? (_speech.LastError != "" ? _speech.LastError : string.IsNullOrEmpty(_speech.LastHeard) ? $"{Label(_sourceId)} · Whisper on {(SpeechFollower.Device == "" ? "…" : SpeechFollower.Device)} · listening…"
               : $"Heard \"{_speech.LastHeard}\" · {_speech.LastScore:P0} match · word {_speech.Position}/{_speech.WordCount}")
            : $"{Label(_sourceId)} · {(Speaking ? "speaking" : "silent")} · ~{Wpm:0} wpm";

    public VoiceFollow(PromptOutput notes)
    {
        _notes = notes;
        _notes.UserMoved += i => _speech?.Resync(i);
    }

    /// <summary>New notes on screen: match against these words (resets to the top on a slide change).</summary>
    public void SetScript(PptNdi.Ppt.NotesDoc doc, bool slideChanged)
    {
        var tokens = ScriptTokens.Tokenize(doc);
        bool same = tokens.Count == _tokens.Count && tokens.Select(t => t.Norm).SequenceEqual(_tokens.Select(t => t.Norm));
        _tokens = tokens;
        if (slideChanged || !same) _speech?.SetScript(_tokens);
    }

    public static string Label(string id) =>
        id.StartsWith("ndi:") ? "NDI " + id[4..] : id.StartsWith("dev:") ? "Local input" : id;

    /// <summary>NDI sources on the network plus local input devices: (id, display name).</summary>
    public static List<(string id, string name)> ListSources()
    {
        var list = new List<(string, string)> { ("", "None") };
        try { list.AddRange(NdiFinder.Sources().Select(n => ("ndi:" + n, "NDI · " + n))); } catch { }
        try
        {
            using var en = new MMDeviceEnumerator();
            list.AddRange(en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Select(d => ("dev:" + d.ID, "Local · " + d.FriendlyName)));
        }
        catch { }
        return list;
    }

    public void Configure(Settings s)
    {
        _an.SensitivityDb = s.VoiceSensitivity;
        _enabled = s.VoiceFollowEnabled;
        _wordMode = s.VoiceFollowMode != "pace";
        _notes.SetVoice(s.VoiceFollowEnabled, s.VoiceSpeedScale);
        _notes.SetWordMode(_enabled && _wordMode);
        lock (_gate)
        {
            bool wantSpeech = _enabled && _wordMode && !string.IsNullOrEmpty(s.VoiceSource);
            if (wantSpeech && _speech == null)
            {
                try
                {
                    if (!SpeechFollower.Available) throw new InvalidOperationException("Whisper model not found (Models/ggml-base.en.bin)");
                    _speech = new SpeechFollower();
                    _speech.SpeakingProbe = () => _an.Speaking;
                    _speech.PositionChanged += i => _notes.FollowWord(i);
                    _speech.Heard += (_, _) => _notes.SetVoiceText(Status);
                    _speech.SetScript(_tokens);
                    _speechError = "";
                }
                catch (Exception ex) { _speechError = "Speech recognition unavailable: " + ex.Message; Log.Write("SpeechFollower", ex); }
            }
            else if (!wantSpeech && _speech != null) { _speech.Dispose(); _speech = null; }
            if (_speech != null) _speech.Threshold = Math.Clamp(s.VoiceMatchThreshold / 100.0, 0.5, 1.0);
        }
        lock (_gate) { if (s.VoiceSource != _sourceId) Start(s.VoiceSource ?? ""); }
    }

    private void Start(string id)
    {
        StopLocked();
        _sourceId = id;
        try
        {
            if (id.StartsWith("ndi:")) _ndi = new NdiAudioReceiver(id[4..], OnNdiAudio);
            else if (id.StartsWith("dev:"))
            {
                using var en = new MMDeviceEnumerator();
                _wasapi = new WasapiCapture(en.GetDevice(id[4..]));
                _wasapi.DataAvailable += OnWasapi;
                _wasapi.StartRecording();
            }
        }
        catch (Exception ex) { Log.Write("VoiceFollow", ex); }
    }

    private unsafe void OnNdiAudio(IntPtr planar, int rate, int ch, int n, int stride)
    {
        if (n <= 0 || ch <= 0) return;
        if (_mono.Length < n) _mono = new float[n];
        float* p = (float*)planar;
        int strideF = stride > 0 ? stride / 4 : n;
        for (int i = 0; i < n; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++) sum += p[c * strideF + i];
            _mono[i] = sum / ch;
        }
        Feed(_mono.AsSpan(0, n), rate);
    }

    private unsafe void OnWasapi(object? s, WaveInEventArgs e)
    {
        var fmt = _wasapi?.WaveFormat; if (fmt == null || e.BytesRecorded == 0) return;
        int ch = fmt.Channels, bps = fmt.BitsPerSample / 8; int n = e.BytesRecorded / (bps * ch);
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt.Encoding == WaveFormatEncoding.Extensible && fmt.BitsPerSample == 32);
        if (_mono.Length < n) _mono = new float[n];
        fixed (byte* b = e.Buffer)
            for (int i = 0; i < n; i++)
            {
                float sum = 0;
                for (int c = 0; c < ch; c++)
                {
                    byte* q = b + (i * ch + c) * bps;
                    sum += isFloat ? *(float*)q : bps == 2 ? *(short*)q / 32768f : 0;
                }
                _mono[i] = sum / ch;
            }
        Feed(_mono.AsSpan(0, n), fmt.SampleRate);
    }

    private void Feed(ReadOnlySpan<float> mono, int rate)
    {
        _an.Process(mono, rate);
        _speech?.Push(mono, rate);
        _lastAudio = DateTime.UtcNow;
        var now = DateTime.UtcNow;
        if ((now - _lastPush).TotalMilliseconds >= 50)
        {
            _lastPush = now;
            _notes.VoiceInput(_an.Speaking, _an.WordsPerSec, _an.LevelDb);
        }
    }

    private void StopLocked()
    {
        _ndi?.Dispose(); _ndi = null;
        if (_wasapi != null)
        {
            _wasapi.DataAvailable -= OnWasapi;
            try { _wasapi.StopRecording(); } catch { }
            _wasapi.Dispose(); _wasapi = null;
        }
        _notes.VoiceInput(false, 0, -90);
    }

    public void Dispose() { lock (_gate) { StopLocked(); _speech?.Dispose(); _speech = null; } }
}
