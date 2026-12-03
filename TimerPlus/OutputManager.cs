using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using TimerPlus.Ndi;

namespace TimerPlus;

/// <summary>
/// Sends each switched-on clock as its own transparent NDI source, using as little bandwidth as possible:
/// a frame goes out only when the picture changes (once a second, twice while flashing over time), plus a
/// keep-alive, and nothing at all while no receiver is connected. Each new picture is drawn just before its
/// second boundary and released exactly on it, so the count stays even and on time.
/// </summary>
public sealed class OutputManager : IDisposable
{
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    private sealed class Output
    {
        public required string Kind;
        public required NdiStillSender Sender;
        public string LastKey = "";
    }

    private readonly ClockEngine _engine;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _run = true, _dirty = true, _rebuild = true;
    private Settings _settings;
    private readonly object _gate = new();
    private readonly Dictionary<string, Output> _outputs = new();
    private ClockRenderer? _renderer;
    private double _lead = 0.03;   // seconds to render ahead of a boundary (adapts to measured render time)

    public string Error { get; private set; } = "";
    public bool NdiReady { get; private set; }
    /// <summary>Latest picture of each clock (frozen, premultiplied), for the window's previews.</summary>
    public event Action<string, BitmapSource>? FrameRendered;
    /// <summary>Raised after each boundary or change, for remotes (on the output thread).</summary>
    public event Action? Ticked;

    public OutputManager(ClockEngine engine, Settings settings)
    {
        _engine = engine; _settings = settings.Clone();
        _engine.Changed += () => { _dirty = true; _wake.Set(); };
        timeBeginPeriod(1);
        _thread = new Thread(Loop) { IsBackground = true, Name = "Timer+ output", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.STA);   // WPF rendering
        _thread.Start();
    }

    public void Apply(Settings s)
    {
        lock (_gate) _settings = s.Clone();
        _rebuild = true; _dirty = true; _wake.Set();
    }

    public IReadOnlyDictionary<string, (string name, int connections, long frames)> Status()
    {
        lock (_gate) return _outputs.Values.ToDictionary(o => o.Kind, o => (o.Sender.Sender.Name, o.Sender.Sender.Connections, Interlocked.Read(ref o.Sender.FramesSent)));
    }

    private void Rebuild()
    {
        Settings s;
        lock (_gate) s = _settings;
        if (!NdiLib.Initialize(out var err)) { Error = err; NdiReady = false; return; }
        NdiReady = true;
        var errors = new List<string>();
        lock (_gate)
        {
            // re-create senders whose name or format changed; drop the ones switched off
            string fmt = $"{s.Width}x{s.Height}@{s.FrameRateN}/{s.FrameRateD}";
            foreach (var kind in _outputs.Keys.ToList())
            {
                var cfg = s.Find(kind);
                var o = _outputs[kind];
                if (cfg is not { Enabled: true } || o.Sender.Sender.Name != cfg.NdiName.Trim() || (string)o.Sender.Tag! != fmt)
                {
                    o.Sender.Dispose();
                    _outputs.Remove(kind);
                }
            }
            foreach (var cfg in s.Clocks.Where(c => c.Enabled))
            {
                if (_outputs.ContainsKey(cfg.Kind)) continue;
                string name = cfg.NdiName.Trim();
                if (name.Length == 0) name = cfg.NdiName = "Timer+ " + cfg.Display;
                try
                {
                    var snd = new NdiStillSender(name, s.FrameRateN, s.FrameRateD, TimeSpan.FromSeconds(2), alpha: true) { Tag = fmt };
                    _outputs[cfg.Kind] = new Output { Kind = cfg.Kind, Sender = snd };
                }
                catch (Exception ex) { errors.Add(ex.Message); }
            }
            foreach (var o in _outputs.Values) o.LastKey = "";
        }
        _renderer = new ClockRenderer(s);
        Error = string.Join("  ", errors);
    }

    private void Loop()
    {
        while (_run)
        {
            try
            {
                if (_rebuild) { _rebuild = false; Rebuild(); }

                if (_dirty)
                {
                    // a control change: show it straight away
                    _dirty = false;
                    double t = ClockEngine.Now;
                    PublishAll(RenderChanged(t));
                    Ticked?.Invoke();
                    continue;
                }

                double now = ClockEngine.Now;
                double boundary = _engine.NextBoundary(now);
                double wakeAt = boundary - _lead;
                int waitMs = (int)Math.Floor((wakeAt - now) * 1000);
                if (waitMs > 0 && _wake.WaitOne(Math.Min(waitMs, 1000))) continue;   // woken early by a change
                if (ClockEngine.Now < wakeAt - 0.002) continue;                      // timed out on the 1 s cap

                // draw the pictures for just after the boundary …
                double t0 = ClockEngine.Now;
                var ready = RenderChanged(boundary + 0.002);
                double took = ClockEngine.Now - t0;
                _lead = Math.Clamp(Math.Max(_lead * 0.9, took * 1.6 + 0.008), 0.015, 0.25);

                // … and release them on it
                while (ClockEngine.Now < boundary - 0.0015) Thread.Sleep(1);
                while (ClockEngine.Now < boundary) Thread.SpinWait(50);
                PublishAll(ready);
                Ticked?.Invoke();
            }
            catch (Exception ex) { Error = ex.Message; Thread.Sleep(200); }
        }
    }

    /// <summary>Render every clock whose picture differs from what was last sent. Returns frames ready to publish.</summary>
    private List<(Output o, byte[] frame, int w, int h)> RenderChanged(double t)
    {
        var list = new List<(Output, byte[], int, int)>();
        var r = _renderer;
        if (r == null) return list;
        List<Output> outs;
        Settings s;
        lock (_gate) { outs = _outputs.Values.ToList(); s = _settings; }
        foreach (var o in outs)
        {
            var face = _engine.Face(o.Kind, t);
            string key = face.Key;
            if (key == o.LastKey) continue;
            o.LastKey = key;
            var bmp = r.Render(face);
            var copy = GC.AllocateUninitializedArray<byte>(r.Buffer.Length, pinned: true);
            Buffer.BlockCopy(r.Buffer, 0, copy, 0, copy.Length);
            list.Add((o, copy, s.Width, s.Height));
            FrameRendered?.Invoke(o.Kind, bmp);
        }
        return list;
    }

    private static unsafe void PublishAll(List<(Output o, byte[] frame, int w, int h)> frames)
    {
        foreach (var (o, frame, w, h) in frames)
            fixed (byte* p = frame) o.Sender.Publish((IntPtr)p, w, h, w * 4);
    }

    public void Dispose()
    {
        _run = false; _wake.Set();
        _thread.Join(2000);
        lock (_gate) { foreach (var o in _outputs.Values) o.Sender.Dispose(); _outputs.Clear(); }
        timeEndPeriod(1);
    }
}
