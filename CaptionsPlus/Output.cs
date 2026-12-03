using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CaptionsPlus.Ndi;

namespace CaptionsPlus;

/// <summary>
/// The one NDI output (transparent, BGRA). A render thread draws the caption board at the chosen frame rate while
/// anything moves, and sends nothing when the picture is still (the still sender repeats it as a keep-alive)
/// or when nobody is receiving. Style changes apply live.
/// </summary>
public sealed class Output : IDisposable
{
    public CaptionBoard Board { get; }
    public string Error { get; private set; } = "";
    public event Action<BitmapSource>? Preview;
    public double RenderMs { get; private set; }

    Settings _s;
    IReadOnlyList<Captioner.Source> _src;
    (Settings s, IReadOnlyList<Captioner.Source> src)? _pending;
    readonly object _gate = new();
    readonly Thread _thread;
    volatile bool _run = true;
    NdiStillSender? _ndi;
    string _ndiKey = "";

    public Output(Settings s, IReadOnlyList<Captioner.Source> sources)
    {
        _s = s.Clone(); _src = sources;
        Board = new CaptionBoard(_s, sources);
        _thread = new Thread(Loop) { IsBackground = true, Name = "Captions+ render", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Configure(Settings s, IReadOnlyList<Captioner.Source> sources)
    {
        lock (_gate) _pending = (s.Clone(), sources);
        Board.Configure(s.Clone(), sources);
    }

    public (string name, int receivers, long frames) Status()
    {
        var n = _ndi;
        return n == null ? (_s.NdiName, 0, 0) : (n.Sender.Name, n.Sender.Connections, Interlocked.Read(ref n.FramesSent));
    }

    void Loop()
    {
        var r = new CaptionRenderer(_s, _src);
        var clock = Stopwatch.StartNew();
        double last = 0, lastPreview = 0;
        int seen = -1; bool wasAnimating = true, previewDirty = true;
        Ndi();
        while (_run)
        {
            double period = 1.0 / Math.Clamp(_s.Fps, 10, 60);
            (Settings s, IReadOnlyList<Captioner.Source> src)? p;
            lock (_gate) { p = _pending; _pending = null; }
            if (p != null) { _s = p.Value.s; _src = p.Value.src; r.Configure(_s, _src); Ndi(); seen = -1; }

            double now = clock.Elapsed.TotalSeconds, dt = Math.Min(0.1, now - last);
            last = now;
            if (seen != Board.Version || wasAnimating || Board.TimerDue)
            {
                seen = Board.Version;
                var sw = Stopwatch.StartNew();
                try
                {
                    var changed = r.Render(Board, dt, out wasAnimating);
                    RenderMs = sw.Elapsed.TotalMilliseconds;
                    unsafe { fixed (byte* f = r.Frame) _ndi?.Publish((IntPtr)f, r.Width, r.Height, r.Width * 4); }
                    previewDirty = true;
                }
                catch (Exception ex) { Log.Write("Render", ex); wasAnimating = false; }
            }
            if (previewDirty && now - lastPreview > 0.1 && Preview != null)
            {
                var bmp = BitmapSource.Create(r.Width, r.Height, 96, 96, PixelFormats.Bgra32, null, r.Frame, r.Width * 4);
                bmp.Freeze();
                Preview(bmp);
                lastPreview = now; previewDirty = false;
            }
            double wait = period - (clock.Elapsed.TotalSeconds - now);
            if (wait > 0.001) Thread.Sleep(TimeSpan.FromSeconds(wait));
        }
        _ndi?.Dispose();
    }

    void Ndi()
    {
        var key = $"{_s.NdiName}|{_s.Fps}";
        if (key == _ndiKey && _ndi != null) return;
        _ndi?.Dispose(); _ndi = null; _ndiKey = key;
        if (!NdiLib.Initialize(out var err)) { Error = err; return; }
        try { _ndi = new NdiStillSender(_s.NdiName, _s.Fps * 1000, 1000, TimeSpan.FromSeconds(1), alpha: true); Error = ""; }
        catch (Exception ex) { Error = ex.Message; }
    }

    public void Dispose() { _run = false; _thread.Join(2000); }
}

/// <summary>Input -> speech engine -> caption board. Started and stopped as a whole.</summary>
public sealed class Session : IDisposable
{
    public MultiInput Input { get; }
    public Captioner Captioner { get; }
    public IReadOnlyList<Captioner.Source> Sources { get; }

    public static List<Captioner.Source> SourcesFor(Settings s)
    {
        if (!s.Advanced) return new() { new Captioner.Source(s.SimpleChannel - 1, "", s.TextColor, s.SimpleGateDb) };
        var list = s.Speakers.Where(x => x.Enabled).Select(x => new Captioner.Source(x.Channel - 1, x.Label.Trim(), x.Color, x.GateDb)).ToList();
        return list.Count > 0 ? list : new() { new Captioner.Source(-1, "", s.TextColor, s.SimpleGateDb) };
    }

    Session(MultiInput input, Captioner cap, IReadOnlyList<Captioner.Source> src) { Input = input; Captioner = cap; Sources = src; }

    public static async Task<Session> Start(Settings s, CaptionBoard board, Func<MultiInput> input, Action<string> status)
    {
        var src = SourcesFor(s);
        var cap = new Captioner(s, src);
        cap.Status += status;
        cap.Words += (i, w) => board.Add(i, w);
        cap.PhraseEnded += board.PhraseEnded;
        await cap.Start(Captioner.ModelPath());
        var inp = input();
        inp.Frame += cap.Feed;
        return new Session(inp, cap, src);
    }

    public void Dispose() { Input.Dispose(); Captioner.Dispose(); }
}
