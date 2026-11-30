using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CaptionsPlus;

/// <summary>
/// Audio from an input device (e.g. a mixer's USB connection with many channels) or a file played in real time,
/// split into channels and resampled to 16 kHz mono each, in 20 ms blocks: Frame(channels[ch][320]).
/// </summary>
public sealed class MultiInput : IDisposable
{
    public const int Rate = 16000, Block = 320;   // 20 ms
    public int Channels { get; private set; }
    public int SourceRate { get; private set; }
    public string Description { get; private set; } = "";
    /// <summary>Peak level per channel (0..1), decaying, for meters.</summary>
    public float[] Peaks = Array.Empty<float>();
    public event Action<float[][]>? Frame;
    public event Action? Ended;

    WasapiCapture? _cap;
    Thread? _thread;
    readonly CancellationTokenSource _cts = new();
    Resampler[] _rs = Array.Empty<Resampler>();
    float[][] _out = Array.Empty<float[]>();
    int _fill;

    public static List<(string id, string name, int channels)> Devices()
    {
        var list = new List<(string, string, int)>();
        foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            int ch = 0;
            try { ch = d.AudioClient.MixFormat.Channels; } catch { }
            list.Add((d.ID, d.FriendlyName, ch));
        }
        return list;
    }

    public static MultiInput FromDevice(string id)
    {
        var en = new MMDeviceEnumerator();
        var dev = string.IsNullOrEmpty(id) ? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console) : en.GetDevice(id);
        var cap = new WasapiCapture(dev, false, 20) { ShareMode = AudioClientShareMode.Shared };
        var m = new MultiInput { _cap = cap };
        m.Setup(cap.WaveFormat.Channels, cap.WaveFormat.SampleRate);
        m.Description = $"{dev.FriendlyName}: {cap.WaveFormat.Channels} channels at {cap.WaveFormat.SampleRate / 1000.0:0.#} kHz";
        var buf = new BufferedWaveProvider(cap.WaveFormat) { DiscardOnBufferOverflow = true, ReadFully = false, BufferDuration = TimeSpan.FromSeconds(2) };
        var sp = buf.ToSampleProvider();
        var tmp = new float[cap.WaveFormat.Channels * 1024];
        cap.DataAvailable += (_, e) =>
        {
            buf.AddSamples(e.Buffer, 0, e.BytesRecorded);
            int n;
            while ((n = sp.Read(tmp, 0, tmp.Length)) > 0) m.Push(tmp, n);
        };
        cap.RecordingStopped += (_, e) => { if (e.Exception != null) Log.Write("Input", e.Exception); };
        cap.StartRecording();
        return m;
    }

    /// <summary>A recording, played in real time (for tests); each channel of the file is a mixer channel.</summary>
    public static MultiInput FromFile(string path)
    {
        var m = new MultiInput();
        var file = new WaveFileReader(path);
        var r = file.ToSampleProvider();
        m.Setup(r.WaveFormat.Channels, r.WaveFormat.SampleRate);
        m.Description = $"{Path.GetFileName(path)}: {r.WaveFormat.Channels} channels";
        m._thread = new Thread(() =>
        {
            var tmp = new float[r.WaveFormat.Channels * (r.WaveFormat.SampleRate / 50)];
            var clock = Stopwatch.StartNew(); long sent = 0;
            int n;
            while (!m._cts.IsCancellationRequested && (n = r.Read(tmp, 0, tmp.Length)) > 0)
            {
                m.Push(tmp, n);
                sent += n / r.WaveFormat.Channels;
                double ahead = sent / (double)r.WaveFormat.SampleRate - clock.Elapsed.TotalSeconds;
                if (ahead > 0.02) Thread.Sleep((int)(ahead * 1000) - 5);
            }
            file.Dispose();
            if (!m._cts.IsCancellationRequested) m.Ended?.Invoke();
        }) { IsBackground = true, Name = "Captions+ file input", Priority = ThreadPriority.AboveNormal };
        m._thread.Start();
        return m;
    }

    void Setup(int channels, int rate)
    {
        Channels = channels; SourceRate = rate;
        Peaks = new float[channels];
        _rs = Enumerable.Range(0, channels).Select(_ => new Resampler(rate, Rate)).ToArray();
        _out = Enumerable.Range(0, channels).Select(_ => new float[Block]).ToArray();
    }

    // interleaved float samples -> per channel 16 kHz blocks
    void Push(float[] inter, int count)
    {
        int ch = Channels, frames = count / ch;
        var per = new float[ch][];
        for (int c = 0; c < ch; c++)
        {
            var mono = new float[frames];
            float p = 0;
            for (int i = 0; i < frames; i++) { float v = inter[i * ch + c]; mono[i] = v; float a = Math.Abs(v); if (a > p) p = a; }
            Peaks[c] = Math.Max(p, Peaks[c] * 0.9f);
            per[c] = _rs[c].Process(mono);
        }
        // all channels resample in lockstep, so they produce the same number of samples
        int made = per[0].Length;
        for (int i = 0; i < made; i++)
        {
            for (int c = 0; c < ch; c++) _out[c][_fill] = i < per[c].Length ? per[c][i] : 0;
            if (++_fill == Block)
            {
                Frame?.Invoke(_out);
                _out = Enumerable.Range(0, ch).Select(_ => new float[Block]).ToArray();
                _fill = 0;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _cap?.StopRecording(); _cap?.Dispose(); } catch { }
        _thread?.Join(1000);
    }
}

/// <summary>Speech-grade resampler: averages each output sample's span of input (anti-alias), then interpolates.</summary>
sealed class Resampler
{
    readonly double _step;        // input samples per output sample
    double _pos;                  // position of the next output sample in the input stream (relative to _hist start)
    float[] _hist = new float[0];
    public Resampler(int from, int to) { _step = from / (double)to; }
    public float[] Process(float[] input)
    {
        var x = new float[_hist.Length + input.Length];
        _hist.CopyTo(x, 0); input.CopyTo(x, _hist.Length);
        var outp = new List<float>(input.Length / Math.Max(1, (int)_step) + 2);
        double half = _step / 2;
        while (_pos + half + 1 < x.Length)
        {
            if (_step <= 1.0001)
            {
                int i0 = (int)_pos; double f = _pos - i0;
                outp.Add((float)(x[i0] * (1 - f) + x[Math.Min(i0 + 1, x.Length - 1)] * f));
            }
            else
            {
                int a = Math.Max(0, (int)Math.Floor(_pos - half)), b = Math.Min(x.Length - 1, (int)Math.Ceiling(_pos + half));
                double s = 0; for (int i = a; i <= b; i++) s += x[i];
                outp.Add((float)(s / (b - a + 1)));
            }
            _pos += _step;
        }
        int keep = (int)Math.Max(0, Math.Floor(_pos - half) - 1);
        keep = Math.Min(keep, x.Length);
        _hist = x[keep..];
        _pos -= keep;
        return outp.ToArray();
    }
}
