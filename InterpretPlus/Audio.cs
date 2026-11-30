using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace InterpretPlus;

/// <summary>Floor audio from a file (played in real time, optionally looped) or an input device, as 48 kHz stereo float.</summary>
public sealed class FloorInput : IDisposable
{
    public const int Rate = 48000;
    public event Action<float[], int>? Audio;          // interleaved stereo, frames
    public event Action? Ended;
    readonly CancellationTokenSource _cts = new();
    WasapiCapture? _cap;
    Thread? _thread;

    public static FloorInput FromFile(string path, bool loop)
    {
        var f = new FloorInput();
        f._thread = new Thread(() => f.PumpFile(path, loop)) { IsBackground = true, Name = "Interpret+ file input", Priority = ThreadPriority.AboveNormal };
        f._thread.Start();
        return f;
    }

    public static FloorInput FromDevice(string id)
    {
        var f = new FloorInput();
        var dev = string.IsNullOrEmpty(id) ? new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                                           : new MMDeviceEnumerator().GetDevice(id);
        var cap = new WasapiCapture(dev) { ShareMode = AudioClientShareMode.Shared };
        f._cap = cap;
        var fmt = cap.WaveFormat;
        var buf = new BufferedWaveProvider(fmt) { DiscardOnBufferOverflow = true, ReadFully = false };
        var conv = ToStereo48k(buf.ToSampleProvider());
        var chunk = new float[Rate / 50 * 2];
        cap.DataAvailable += (_, e) =>
        {
            buf.AddSamples(e.Buffer, 0, e.BytesRecorded);
            int n;
            while ((n = conv.Read(chunk, 0, chunk.Length)) > 0) f.Audio?.Invoke(chunk, n / 2);
        };
        cap.StartRecording();
        return f;
    }

    static ISampleProvider ToStereo48k(ISampleProvider s)
    {
        if (s.WaveFormat.Channels == 1) s = new MonoToStereoSampleProvider(s);
        else if (s.WaveFormat.Channels > 2) s = new MultiplexingSampleProvider(new[] { s }, 2);
        if (s.WaveFormat.SampleRate != Rate) s = new WdlResamplingSampleProvider(s, Rate);
        return s;
    }

    void PumpFile(string path, bool loop)
    {
        var chunk = new float[Rate / 50 * 2];   // 20 ms
        var clock = Stopwatch.StartNew(); long sent = 0;
        do
        {
            using var r = new AudioFileReader(path);
            var src = ToStereo48k(r);
            int n;
            while (!_cts.IsCancellationRequested && (n = src.Read(chunk, 0, chunk.Length)) > 0)
            {
                Audio?.Invoke(chunk, n / 2);
                sent += n / 2;
                double ahead = sent / (double)Rate - clock.Elapsed.TotalSeconds;
                if (ahead > 0.02) Thread.Sleep((int)(ahead * 1000) - 5);
            }
        } while (loop && !_cts.IsCancellationRequested);
        if (!_cts.IsCancellationRequested) Ended?.Invoke();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _cap?.StopRecording(); _cap?.Dispose(); } catch { }
        _thread?.Join(1000);
    }
}

/// <summary>Plays a queue of clips one after another (the spoken translations), silence in between.</summary>
public sealed class ClipQueue : ISampleProvider
{
    readonly Queue<float[]> _q = new();
    float[]? _cur; int _pos;
    readonly object _gate = new();
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(FloorInput.Rate, 2);
    public bool Speaking { get { lock (_gate) return _cur != null || _q.Count > 0; } }
    public event Action? Started;
    public void Enqueue(float[] stereo) { lock (_gate) _q.Enqueue(stereo); }
    public void Clear() { lock (_gate) { _q.Clear(); _cur = null; } }
    public int Read(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            int i = 0;
            while (i < count)
            {
                if (_cur == null)
                {
                    if (_q.Count == 0) break;
                    _cur = _q.Dequeue(); _pos = 0; Started?.Invoke();
                }
                int n = Math.Min(count - i, _cur.Length - _pos);
                Array.Copy(_cur, _pos, buffer, offset + i, n);
                i += n; _pos += n;
                if (_pos >= _cur.Length) _cur = null;
            }
            Array.Clear(buffer, offset + i, count - i);
            return count;
        }
    }
}

/// <summary>Passes samples through and remembers the peak level (for the meters), with an optional mute.</summary>
public sealed class Meter : ISampleProvider
{
    readonly ISampleProvider _src;
    public float Peak; public volatile bool Mute;
    public Action<float[], int, int>? Tap;
    public Meter(ISampleProvider src) { _src = src; }
    public WaveFormat WaveFormat => _src.WaveFormat;
    public int Read(float[] buffer, int offset, int count)
    {
        int n = _src.Read(buffer, offset, count);
        if (Mute) Array.Clear(buffer, offset, n);
        float p = 0;
        for (int i = 0; i < n; i++) { float a = Math.Abs(buffer[offset + i]); if (a > p) p = a; }
        Peak = Math.Max(p, Peak * 0.85f);
        Tap?.Invoke(buffer, offset, n);
        return n;
    }
}

public static class Devices
{
    public static List<(string id, string name)> Outputs()
    {
        var list = new List<(string, string)> { ("", "Default output") };
        foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) list.Add((d.ID, d.FriendlyName));
        return list;
    }
    public static List<(string id, string name)> Inputs()
    {
        var list = new List<(string, string)> { ("", "Default input") };
        foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) list.Add((d.ID, d.FriendlyName));
        return list;
    }
    public static IWavePlayer Open(string id, ISampleProvider src)
    {
        var dev = string.IsNullOrEmpty(id) ? new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : new MMDeviceEnumerator().GetDevice(id);
        var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 60);
        o.Init(src);
        o.Play();
        return o;
    }
}
