using PptNdi.Capture;
using PptNdi.Ndi;
using PptNdi.Ppt;

namespace PptNdi.Outputs;

/// <summary>Live capture of the slide show window (video + audio) to NDI.</summary>
public sealed class SlideOutput : IDisposable
{
    private readonly NdiVideoPump _pump;
    private readonly AudioSource? _audio;
    private WindowCapture? _capture;
    private readonly object _gate = new();
    private byte[]? _ph; private int _phW, _phH;
    private long _lastFrames;
    private DateTime _lastStat = DateTime.UtcNow;

    public double CaptureFps { get; private set; }
    public string CaptureInfo => _capture == null ? "Idle (no slide show)" : $"{_capture.Width}x{_capture.Height}";
    public string AudioInfo => _audio?.Status ?? "Off";
    public float AudioPeak => _audio?.PeakLevel ?? 0;
    public int Connections => _pump.Sender.Connections;
    /// <summary>The slide feed's pump: the presenter view reads its newest frame from here.</summary>
    public NdiVideoPump Pump => _pump;
    public string? LastError { get; private set; }

    public SlideOutput(Settings s)
    {
        var (n, d) = Settings.ParseFps(s.SlideFps);
        _pump = new NdiVideoPump(s.SlideName, n, d, s.OutputWidth, s.OutputHeight, continuous: true);
        if (s.AudioEnabled)
        {
            _audio = new AudioSource((p, rate, ch, samples) => _pump.Sender.SendAudio(p, rate, ch, samples));
            try { _audio.Start(s.AudioDeviceId); } catch (Exception ex) { LastError = "Audio: " + ex.Message; }
        }
    }

    /// <summary>Branded still shown whenever the slide show isn't being captured.</summary>
    public unsafe void SetPlaceholder(byte[] frame, int w, int h)
    {
        lock (_gate)
        {
            _ph = frame; _phW = w; _phH = h;
            if (_capture == null) PublishPlaceholderLocked();
        }
    }

    private unsafe void PublishPlaceholderLocked()
    {
        if (_ph == null) return;
        fixed (byte* p = _ph) _pump.Publish((IntPtr)p, _phW, _phH, _phW * 4);
    }

    public void OnSnapshot(PptSnapshot s)
    {
        if (s.InShow && s.ShowHwnd != IntPtr.Zero) Attach(s.ShowHwnd);
        else Detach();
    }

    private void Attach(IntPtr hwnd)
    {
        lock (_gate)
        {
            if (_capture?.Hwnd == hwnd) return;
            DetachLocked();
            try
            {
                var cap = new WindowCapture(hwnd, (p, w, h, stride) => _pump.Publish(p, w, h, stride));
                cap.Closed += () => ThreadPool.QueueUserWorkItem(_ => Detach());
                _capture = cap;
                LastError = null;
            }
            catch (Exception ex) { LastError = "Capture: " + ex.Message; }
        }
    }

    private void Detach() { lock (_gate) DetachLocked(); }

    private void DetachLocked()
    {
        if (_capture == null) return;
        var (w, h) = (_capture.Width, _capture.Height);
        _capture.Dispose();
        _capture = null;
        if (_ph != null) PublishPlaceholderLocked();
        else if (w > 0 && h > 0) _pump.PublishBlack(w, h);
    }

    public void UpdateStats()
    {
        var now = DateTime.UtcNow;
        long f = _capture?.FramesCaptured ?? 0;
        double dt = (now - _lastStat).TotalSeconds;
        if (dt > 0.2) { CaptureFps = Math.Max(0, (f - _lastFrames) / dt); _lastFrames = f; _lastStat = now; }
    }

    public void Dispose()
    {
        Detach();
        _audio?.Dispose();
        _pump.Dispose();
    }
}
