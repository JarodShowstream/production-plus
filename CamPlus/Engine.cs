using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using CamPlus.Ndi;

namespace CamPlus;

/// <summary>One live NDI source.</summary>
public sealed class LiveSource : IDisposable
{
    public string Key { get; }
    public string Name { get; }
    public IFrameSink Sink { get; }
    readonly IDisposable _owner;
    public Action? OnDispose;
    public LiveSource(string key, string name, IFrameSink sink, IDisposable owner) { Key = key; Name = name; Sink = sink; _owner = owner; }
    public int Connections { get { try { return Sink.Sender.Connections; } catch { return 0; } } }
    /// <summary>NDI's cheap raw count: for per-frame "anyone watching?" checks.</summary>
    public int RawConnections { get { try { return Sink.Sender.RawConnections; } catch { return 0; } } }
    public void Dispose() { OnDispose?.Invoke(); _owner.Dispose(); }
}

/// <summary>Keeps the set of NDI sources in sync with the settings; only sources whose look changed are recreated.</summary>
public sealed class Engine : IDisposable
{
    /// <summary>How often an unchanged still is re-sent to connected receivers.</summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(1);

    readonly RenderThread _render = new("Placeholder+ render");
    readonly Dictionary<string, LiveSource> _live = new();   // by NDI name
    public Settings S { get; private set; }
    public string LastError { get; private set; } = "";

    public Engine(Settings s) { S = s; }

    public IReadOnlyDictionary<string, LiveSource> Live => _live;

    static string Fmt(Settings s) => $"{s.Width}x{s.Height}@{s.FrameRateN}/{s.FrameRateD}";
    static string CamKey(string label, string style, string fmt) => $"cam|{label}|{style}|{fmt}";
    static string TestKey(string pattern, string motion, string fmt) => $"test|{pattern}|{motion}|{fmt}";

    public void Apply(Settings s)
    {
        S = s;
        var errors = new List<string>();
        var wanted = new Dictionary<string, (string key, Func<LiveSource> make)>(StringComparer.OrdinalIgnoreCase);
        string fmt = Fmt(s);

        for (int i = 0; i < s.CamCount; i++)
        {
            var c = s.Cam(i);
            if (!c.Enabled) continue;
            var name = c.Name.Trim();
            if (name.Length == 0) continue;
            if (wanted.ContainsKey(name)) { errors.Add($"Duplicate name \"{name}\" skipped."); continue; }
            string label = c.Label, style = s.Style;
            wanted[name] = (CamKey(label, style, fmt), () => MakeCamera(name, label, style, fmt));
        }
        if (s.TestEnabled)
        {
            var name = s.TestName.Trim();
            if (name.Length > 0)
            {
                if (wanted.ContainsKey(name)) errors.Add($"Duplicate name \"{name}\" skipped.");
                else
                {
                    string pat = s.TestPattern, motion = s.TestMotion;
                    wanted[name] = (TestKey(pat, motion, fmt), () => MakeTest(name, pat, motion, fmt));
                }
            }
        }

        foreach (var name in _live.Keys.ToList())
            if (!wanted.TryGetValue(name, out var w) || w.key != _live[name].Key)
            {
                _live[name].Dispose();
                _live.Remove(name);
            }

        foreach (var (name, w) in wanted)
        {
            if (_live.ContainsKey(name)) continue;
            try { _live[name] = w.make(); }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        LastError = string.Join("  ", errors);
    }

    // A camera placeholder never changes: render once, then the still sender re-sends it
    // once a second, and only while something is connected.
    LiveSource MakeCamera(string name, string label, string style, string fmt)
    {
        var st = S;
        int w = st.Width, h = st.Height;
        var still = new NdiStillSender(name, st.FrameRateN, st.FrameRateD, KeepAlive);
        _render.Dispatcher.Invoke(() =>
        {
            var surf = new OffscreenSurface(w, h);
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen()) Painter.Camera(dc, w, h, label, style, name);
            surf.Render(v, still);
        });
        return new LiveSource(CamKey(label, style, fmt), name, still, still);
    }

    LiveSource MakeTest(string name, string pattern, string motion, string fmt)
    {
        var st = S;
        if (pattern == "phil")
        {
            // PHIL dance loop: full motion with its own music, swapped in for bars and tone
            var phil = new PhilSender(name, st.Width, st.Height, st.FrameRateN, st.FrameRateD, () => S);
            return new LiveSource(TestKey(pattern, motion, fmt), name, phil, phil);
        }
        int w = st.Width, h = st.Height, n = st.FrameRateN, d = st.FrameRateD;
        double fps = (double)n / d;
        bool full = motion == "full";
        string fmtText = Painter.FormatText(w, h, n, d) + (full ? "" : " · low bandwidth");

        IFrameSink sink;
        IDisposable owner;
        if (full) { var pump = new NdiVideoPump(name, n, d, w, h); sink = pump; owner = pump; }
        else { var still = new NdiStillSender(name, n, d, TimeSpan.FromSeconds(2)); sink = still; owner = still; }   // the clock already refreshes it every second
        var src = new LiveSource(TestKey(pattern, motion, fmt), name, sink, owner);

        DispatcherTimer? timer = null;
        _render.Dispatcher.Invoke(() =>
        {
            var surf = new OffscreenSurface(w, h);
            var bgRtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            var bv = new DrawingVisual();
            using (var dc = bv.RenderOpen()) Painter.Bars(dc, w, h, pattern);
            bgRtb.Render(bv); bgRtb.Freeze();
            var sw = Stopwatch.StartNew();
            bool first = true;
            void Frame()
            {
                // Nobody watching: don't spend CPU drawing frames no one will receive
                if (!first && src.RawConnections == 0) return;
                first = false;
                var now = DateTime.Now;
                double t = full ? sw.Elapsed.TotalSeconds : Math.Floor(sw.Elapsed.TotalSeconds);
                double phase = t / 4 % 2; phase = phase > 1 ? 2 - phase : phase;
                var v = new DrawingVisual();
                using (var dc = v.RenderOpen())
                {
                    dc.DrawImage(bgRtb, new System.Windows.Rect(0, 0, w, h));
                    Painter.TestOverlay(dc, w, h, name, fmtText, now, fps, phase, showFrames: full);
                }
                surf.Render(v, sink);
            }
            Frame();
            timer = new DispatcherTimer(DispatcherPriority.Render, _render.Dispatcher)
            { Interval = full ? TimeSpan.FromSeconds(1 / fps) : TimeSpan.FromMilliseconds(250) };
            int lastSecond = -1;
            timer.Tick += (_, _) =>
            {
                if (!full)
                {
                    // low bandwidth: one new picture per second (on the second, so the clock is right)
                    int sec = DateTime.Now.Second;
                    if (sec == lastSecond) return;
                    lastSecond = sec;
                }
                Frame();
            };
            timer.Start();
        });

        var tone = new ToneSender(sink.Sender, () => S);
        src.OnDispose = () =>
        {
            tone.Dispose();
            try { _render.Dispatcher.Invoke(() => timer?.Stop()); } catch { }
        };
        return src;
    }

    public void Dispose()
    {
        foreach (var s in _live.Values) s.Dispose();
        _live.Clear();
        _render.Dispose();
    }
}

/// <summary>Continuous sine line-up tone (48 kHz stereo). Optional EBU-style ident: left channel drops out 250 ms every 3 s.
/// Nothing is sent while no receiver is connected.</summary>
public sealed unsafe class ToneSender : IDisposable
{
    const int Rate = 48000, Chunk = 960;   // 20 ms
    readonly NdiSender _sender;
    readonly Func<Settings> _settings;
    readonly Thread _thread;
    volatile bool _run = true;

    public ToneSender(NdiSender sender, Func<Settings> settings)
    {
        _sender = sender; _settings = settings;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Placeholder+ tone", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    void Loop()
    {
        var buf = GC.AllocateArray<float>(Chunk * 2, pinned: true);
        double ph = 0;
        long sent = 0;
        var clock = Stopwatch.StartNew();
        int checkIn = 0, conn = 0;
        while (_run)
        {
            if (--checkIn <= 0) { conn = _sender.RawConnections; checkIn = 10; }   // every ~200 ms
            var s = _settings();
            bool send = conn > 0 && s.ToneEnabled;
            if (send)
            {
                // NDI convention: float 1.0 = +4 dBu = -20 dBFS (20 dB headroom)
                double amp = Math.Pow(10, (s.ToneLevelDb + 20) / 20);
                double step = 2 * Math.PI * Math.Clamp(s.ToneFreq, 20, 20000) / Rate;
                for (int i = 0; i < Chunk; i++)
                {
                    float v = (float)(amp * Math.Sin(ph));
                    ph += step; if (ph > 2 * Math.PI) ph -= 2 * Math.PI;
                    long t = sent + i;
                    bool leftOff = s.ToneIdent && t % (Rate * 3) < Rate / 4;
                    buf[i] = leftOff ? 0 : v;
                    buf[Chunk + i] = v;
                }
                fixed (float* p = buf) _sender.SendAudio((IntPtr)p, Rate, 2, Chunk);
            }
            sent += Chunk;
            double ahead = sent / (double)Rate - clock.Elapsed.TotalSeconds;
            if (ahead > 0.04) Thread.Sleep((int)((ahead - 0.02) * 1000));
        }
    }

    public void Dispose() { _run = false; _thread.Join(1000); }
}
