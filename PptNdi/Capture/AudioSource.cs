using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PptNdi.Capture;

/// <summary>WASAPI loopback of an output device, delivered as planar float.</summary>
public sealed unsafe class AudioSource : IDisposable
{
    private WasapiLoopbackCapture? _cap;
    private readonly Action<IntPtr, int, int, int> _sink; // planar ptr, rate, channels, samples
    private float[] _planar = Array.Empty<float>();
    public volatile float PeakLevel;
    public string Status { get; private set; } = "Off";

    public AudioSource(Action<IntPtr, int, int, int> sink) => _sink = sink;

    public static List<(string id, string name)> ListOutputDevices()
    {
        using var en = new MMDeviceEnumerator();
        return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(d => (d.ID, d.FriendlyName)).ToList();
    }

    public void Start(string? deviceId)
    {
        Stop();
        using var en = new MMDeviceEnumerator();
        MMDevice dev = string.IsNullOrEmpty(deviceId)
            ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : en.GetDevice(deviceId);
        _cap = new WasapiLoopbackCapture(dev);
        _cap.DataAvailable += OnData;
        _cap.StartRecording();
        Status = $"{dev.FriendlyName} ({_cap.WaveFormat.SampleRate} Hz, {_cap.WaveFormat.Channels} ch)";
    }

    private void OnData(object? s, WaveInEventArgs e)
    {
        var cap = _cap;
        if (cap == null) return;
        var fmt = cap.WaveFormat;
        int ch = fmt.Channels, bps = fmt.BitsPerSample / 8;
        if (e.BytesRecorded == 0 || ch == 0 || bps == 0) return;
        int samples = e.BytesRecorded / (bps * ch);
        if (_planar.Length < samples * ch) _planar = GC.AllocateArray<float>(samples * ch, pinned: true);
        float peak = 0;
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt.Encoding == WaveFormatEncoding.Extensible && fmt.BitsPerSample == 32);
        fixed (byte* src = e.Buffer)
        fixed (float* dst = _planar)
        {
            for (int i = 0; i < samples; i++)
                for (int c = 0; c < ch; c++)
                {
                    float v;
                    byte* p = src + (i * ch + c) * bps;
                    if (isFloat) v = *(float*)p;
                    else if (bps == 2) v = *(short*)p / 32768f;
                    else if (bps == 3) v = ((p[0] << 8 | p[1] << 16 | p[2] << 24) >> 8) / 8388608f;
                    else if (bps == 4) v = *(int*)p / 2147483648f;
                    else v = 0;
                    dst[c * samples + i] = v;
                    float a = Math.Abs(v); if (a > peak) peak = a;
                }
            PeakLevel = peak;
            _sink((IntPtr)dst, fmt.SampleRate, ch, samples);
        }
    }

    public void Stop()
    {
        var cap = _cap;
        _cap = null;
        if (cap != null)
        {
            cap.DataAvailable -= OnData;
            try { cap.StopRecording(); } catch { }
            cap.Dispose();
        }
        Status = "Off";
        PeakLevel = 0;
    }

    public void Dispose() => Stop();
}
