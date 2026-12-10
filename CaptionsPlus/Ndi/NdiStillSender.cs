namespace CaptionsPlus.Ndi;

/// <summary>Anything a rendered frame can be handed to.</summary>
public interface IFrameSink
{
    void Publish(IntPtr src, int w, int h, int srcStride);
    NdiSender Sender { get; }
}

/// <summary>
/// Low-bandwidth sender for still / slow-changing pictures. Unclocked: a frame goes out only when
/// (a) the picture changed, (b) a new receiver connects, or (c) the keep-alive interval passes —
/// and never while nobody is connected. The declared frame rate stays the project rate so
/// switchers treat it as a normal source and simply hold the last frame.
/// </summary>
public sealed unsafe class NdiStillSender : IFrameSink, IDisposable
{
    public NdiSender Sender { get; }
    readonly int _n, _d;
    readonly TimeSpan _keepAlive;
    readonly bool _alpha;
    readonly object _gate = new();
    readonly AutoResetEvent _wake = new(false);
    readonly Thread _thread;
    volatile bool _run = true;
    byte[] _frame = Array.Empty<byte>(), _send = Array.Empty<byte>();
    int _w, _h;
    bool _have, _dirty;

    public long FramesSent;
    public object? Tag { get; init; }

    public NdiStillSender(string name, int frN, int frD, TimeSpan keepAlive, bool alpha = false)
    {
        Sender = new NdiSender(name, clockVideo: false);
        _n = frN; _d = frD; _keepAlive = keepAlive; _alpha = alpha;
        _thread = new Thread(Loop) { IsBackground = true, Name = "NDI still " + name };
        _thread.Start();
    }

    public void Publish(IntPtr src, int w, int h, int srcStride)
    {
        lock (_gate)
        {
            int row = w * 4, need = row * h;
            if (_frame.Length < need) _frame = GC.AllocateArray<byte>(need, pinned: true);
            fixed (byte* dst = _frame)
            {
                if (srcStride == row) Buffer.MemoryCopy((void*)src, dst, need, need);
                else for (int y = 0; y < h; y++) Buffer.MemoryCopy((byte*)src + (long)y * srcStride, dst + (long)y * row, row, row);
            }
            _w = w; _h = h; _have = true; _dirty = true;
        }
        _wake.Set();
    }

    void Loop()
    {
        var last = DateTime.MinValue;
        int lastConn = 0;
        while (_run)
        {
            _wake.WaitOne(100);
            if (!_run) break;
            int conn = Sender.RawConnections;
            bool newRx = conn > lastConn;
            lastConn = conn;
            if (conn == 0) continue;                          // nobody watching: send nothing

            int w, h;
            lock (_gate)
            {
                if (!_have) continue;
                if (!(_dirty || newRx || DateTime.UtcNow - last >= _keepAlive)) continue;
                int need = _w * _h * 4;
                if (_send.Length < need) _send = GC.AllocateArray<byte>(need, pinned: true);
                Buffer.BlockCopy(_frame, 0, _send, 0, need);
                w = _w; h = _h; _dirty = false;
            }
            fixed (byte* p = _send) Sender.SendVideo((IntPtr)p, w, h, w * 4, _n, _d, _alpha);
            last = DateTime.UtcNow;
            Interlocked.Increment(ref FramesSent);
        }
    }

    public void Dispose()
    {
        _run = false; _wake.Set();
        _thread.Join(2000);
        Sender.Dispose();
    }
}
