using System.Reflection;
using System.Runtime.InteropServices;

namespace PptNdi.Ndi;

[StructLayout(LayoutKind.Sequential)]
internal struct NdiSendCreate
{
    public IntPtr p_ndi_name;
    public IntPtr p_groups;
    public byte clock_video;
    public byte clock_audio;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NdiVideoFrameV2
{
    public int xres, yres;
    public uint FourCC;
    public int frame_rate_N, frame_rate_D;
    public float picture_aspect_ratio;
    public int frame_format_type;
    public long timecode;
    public IntPtr p_data;
    public int line_stride_in_bytes;
    public IntPtr p_metadata;
    public long timestamp;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NdiAudioFrameV2
{
    public int sample_rate, no_channels, no_samples;
    public long timecode;
    public IntPtr p_data;
    public int channel_stride_in_bytes;
    public IntPtr p_metadata;
    public long timestamp;
}

internal static class NdiLib
{
    private const string Dll = "Processing.NDI.Lib.x64.dll";
    public const uint FourCC_BGRX = 0x58524742; // B G R X
    public const long TimecodeSynthesize = long.MaxValue;
    private static bool? _init;

    static NdiLib() => NativeLibrary.SetDllImportResolver(typeof(NdiLib).Assembly, Resolve);

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (!name.Equals(Dll, StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
        var dirs = new List<string> { AppContext.BaseDirectory };
        foreach (var v in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5", "NDI_RUNTIME_DIR_V4" })
        {
            var d = Environment.GetEnvironmentVariable(v);
            if (!string.IsNullOrEmpty(d)) dirs.Add(d);
        }
        foreach (var d in dirs)
        {
            var p = Path.Combine(d, Dll);
            if (File.Exists(p) && NativeLibrary.TryLoad(p, out var h)) return h;
        }
        return IntPtr.Zero;
    }

    public static bool Initialize(out string error)
    {
        error = "";
        if (_init.HasValue) return _init.Value;
        try { _init = NDIlib_initialize(); if (!_init.Value) error = "NDIlib_initialize failed (unsupported CPU?)"; }
        catch (DllNotFoundException) { _init = false; error = "NDI Runtime not found. Install NDI Tools / NDI Runtime from ndi.video."; }
        return _init.Value;
    }

    [DllImport(Dll)][return: MarshalAs(UnmanagedType.U1)] private static extern bool NDIlib_initialize();
    [DllImport(Dll)] public static extern IntPtr NDIlib_send_create(ref NdiSendCreate c);
    [DllImport(Dll)] public static extern void NDIlib_send_destroy(IntPtr p);
    [DllImport(Dll)] public static extern void NDIlib_send_send_video_v2(IntPtr p, ref NdiVideoFrameV2 f);
    [DllImport(Dll)] public static extern void NDIlib_send_send_audio_v2(IntPtr p, ref NdiAudioFrameV2 f);
    [DllImport(Dll)] public static extern int NDIlib_send_get_no_connections(IntPtr p, uint timeoutMs);

    // ---- find / receive (used for Voice follow) ----
    [DllImport(Dll)] public static extern IntPtr NDIlib_find_create_v2(ref NdiFindCreate c);
    [DllImport(Dll)] public static extern void NDIlib_find_destroy(IntPtr p);
    [DllImport(Dll)] public static extern IntPtr NDIlib_find_get_current_sources(IntPtr p, out uint count);
    [DllImport(Dll)] public static extern IntPtr NDIlib_recv_create_v3(ref NdiRecvCreateV3 c);
    [DllImport(Dll)] public static extern void NDIlib_recv_destroy(IntPtr p);
    [DllImport(Dll)] public static extern int NDIlib_recv_capture_v2(IntPtr p, IntPtr video, ref NdiAudioFrameV2 audio, IntPtr metadata, uint timeoutMs);
    [DllImport(Dll)] public static extern void NDIlib_recv_free_audio_v2(IntPtr p, ref NdiAudioFrameV2 audio);
}

[StructLayout(LayoutKind.Sequential)]
internal struct NdiFindCreate { public byte show_local_sources; public IntPtr p_groups; public IntPtr p_extra_ips; }

[StructLayout(LayoutKind.Sequential)]
internal struct NdiSource { public IntPtr p_ndi_name; public IntPtr p_url_address; }

[StructLayout(LayoutKind.Sequential)]
internal struct NdiRecvCreateV3
{
    public NdiSource source_to_connect_to;
    public int color_format;   // 100 = fastest
    public int bandwidth;      // 10 = audio only
    public byte allow_video_fields;
    public IntPtr p_ndi_recv_name;
}

/// <summary>Keeps a running NDI discovery and lists the source names on the network.</summary>
public static class NdiFinder
{
    private static IntPtr _find;
    private static readonly object Gate = new();

    public static List<string> Sources()
    {
        lock (Gate)
        {
            if (_find == IntPtr.Zero)
            {
                var c = new NdiFindCreate { show_local_sources = 1 };
                _find = NdiLib.NDIlib_find_create_v2(ref c);
                if (_find == IntPtr.Zero) return new();
            }
            var list = new List<string>();
            var arr = NdiLib.NDIlib_find_get_current_sources(_find, out uint n);
            int size = Marshal.SizeOf<NdiSource>();
            for (int i = 0; i < n; i++)
            {
                var src = Marshal.PtrToStructure<NdiSource>(arr + i * size);
                var name = Marshal.PtrToStringUTF8(src.p_ndi_name);
                if (!string.IsNullOrEmpty(name)) list.Add(name);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }
    }

    /// <summary>The address ("ip:port") NDI advertises for a source on the given machine, or null until discovery sees it.</summary>
    public static string? UrlOf(string machine, string sourceName)
    {
        Sources(); // makes sure discovery is running
        lock (Gate)
        {
            if (_find == IntPtr.Zero) return null;
            var arr = NdiLib.NDIlib_find_get_current_sources(_find, out uint n);
            int size = Marshal.SizeOf<NdiSource>();
            for (int i = 0; i < n; i++)
            {
                var src = Marshal.PtrToStructure<NdiSource>(arr + i * size);
                var name = Marshal.PtrToStringUTF8(src.p_ndi_name) ?? "";
                if (name.Equals($"{machine} ({sourceName})", StringComparison.OrdinalIgnoreCase)) return Marshal.PtrToStringUTF8(src.p_url_address);
            }
            return null;
        }
    }
}

/// <summary>Audio-only NDI receiver. Delivers planar float audio on a background thread.</summary>
public sealed class NdiAudioReceiver : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _run = true;
    private readonly string _source;
    private readonly Action<IntPtr, int, int, int, int> _onAudio; // planar ptr, rate, channels, samples, strideBytes
    public volatile bool Receiving;

    public NdiAudioReceiver(string sourceName, Action<IntPtr, int, int, int, int> onAudio)
    {
        _source = sourceName; _onAudio = onAudio;
        _thread = new Thread(Loop) { IsBackground = true, Name = "NDI audio recv" };
        _thread.Start();
    }

    private void Loop()
    {
        IntPtr name = Marshal.StringToCoTaskMemUTF8(_source);
        IntPtr recvName = Marshal.StringToCoTaskMemUTF8("PPT+ Voice follow");
        var c = new NdiRecvCreateV3
        {
            source_to_connect_to = new NdiSource { p_ndi_name = name },
            color_format = 100, bandwidth = 10, allow_video_fields = 1, p_ndi_recv_name = recvName,
        };
        IntPtr recv = NdiLib.NDIlib_recv_create_v3(ref c);
        try
        {
            if (recv == IntPtr.Zero) return;
            var lastAudio = DateTime.MinValue;
            while (_run)
            {
                var f = new NdiAudioFrameV2();
                int type = NdiLib.NDIlib_recv_capture_v2(recv, IntPtr.Zero, ref f, IntPtr.Zero, 200);
                if (type == 2) // audio
                {
                    try { _onAudio(f.p_data, f.sample_rate, f.no_channels, f.no_samples, f.channel_stride_in_bytes); }
                    finally { NdiLib.NDIlib_recv_free_audio_v2(recv, ref f); }
                    lastAudio = DateTime.UtcNow;
                }
                Receiving = (DateTime.UtcNow - lastAudio).TotalSeconds < 1;
            }
        }
        finally
        {
            if (recv != IntPtr.Zero) NdiLib.NDIlib_recv_destroy(recv);
            Marshal.FreeCoTaskMem(name); Marshal.FreeCoTaskMem(recvName);
            Receiving = false;
        }
    }

    public void Dispose() { _run = false; _thread.Join(1500); }
}

/// <summary>One NDI source.</summary>
public sealed class NdiSender : IDisposable
{
    private IntPtr _inst, _name;
    public string Name { get; }

    private readonly Showstream.Ndi.FeedMeter _meter;

    public NdiSender(string name, bool clockVideo)
    {
        _meter = Showstream.Ndi.FeedMeter.For(name);
        Name = name;
        _name = Marshal.StringToCoTaskMemUTF8(name);
        var c = new NdiSendCreate { p_ndi_name = _name, clock_video = (byte)(clockVideo ? 1 : 0), clock_audio = 0 };
        _inst = NdiLib.NDIlib_send_create(ref c);
        if (_inst == IntPtr.Zero) throw new InvalidOperationException($"Could not create NDI source '{name}' — is another app on this PC already using that name? Rename it below and click Apply.");
    }

    private int _port;

    /// <summary>Tells Sentry+ this feed sends only when its picture changes, so a low frame rate is normal.</summary>
    public bool Still { set => _meter.Still = value; }

    /// <summary>NDI's own count of open connections (cheap; 0 means nobody is receiving).</summary>
    public int RawConnections => _inst == IntPtr.Zero ? 0 : NdiLib.NDIlib_send_get_no_connections(_inst, 0);

    /// <summary>How many PCs receive this feed (NDI's own count is connections, 2 or 3 per receiver).</summary>
    public int Connections
    {
        get
        {
            int n = RawConnections;
            if (n == 0) return 0;
            if (_port == 0) _port = Showstream.Ndi.NdiReceivers.PortOf(NdiFinder.UrlOf(System.Net.Dns.GetHostName(), Name));
            int pcs = Showstream.Ndi.NdiReceivers.Pcs(_port);
            // shortcut: only sees TCP; if NDI carries a feed some other way we see none, so show NDI's raw count rather than 0
            return pcs > 0 ? pcs : n;
        }
    }

    public void SendVideo(IntPtr data, int w, int h, int stride, int frN, int frD)
    {
        if (_inst == IntPtr.Zero) return;
        var f = new NdiVideoFrameV2
        {
            xres = w, yres = h, FourCC = NdiLib.FourCC_BGRX, frame_rate_N = frN, frame_rate_D = frD,
            picture_aspect_ratio = (float)w / h, frame_format_type = 1, timecode = NdiLib.TimecodeSynthesize,
            p_data = data, line_stride_in_bytes = stride
        };
        NdiLib.NDIlib_send_send_video_v2(_inst, ref f);
        _meter.Mark(w, h, frN, frD);
    }

    /// <summary>Planar float audio.</summary>
    public void SendAudio(IntPtr planar, int sampleRate, int channels, int samples)
    {
        if (_inst == IntPtr.Zero) return;
        var f = new NdiAudioFrameV2
        {
            sample_rate = sampleRate, no_channels = channels, no_samples = samples,
            timecode = NdiLib.TimecodeSynthesize, p_data = planar, channel_stride_in_bytes = samples * 4
        };
        NdiLib.NDIlib_send_send_audio_v2(_inst, ref f);
    }

    public void Dispose()
    {
        if (_inst != IntPtr.Zero) { NdiLib.NDIlib_send_destroy(_inst); _inst = IntPtr.Zero; }
        if (_name != IntPtr.Zero) { Marshal.FreeCoTaskMem(_name); _name = IntPtr.Zero; }
    }
}

/// <summary>Sends the latest published frame continuously at a fixed (NDI-clocked) frame rate.</summary>
public sealed unsafe class NdiVideoPump : IDisposable
{
    public NdiSender Sender { get; }
    private readonly int _n, _d;
    private readonly Thread _thread;
    private volatile bool _run = true;
    private readonly object _gate = new();
    private byte[] _pending, _send;
    private int _pw, _ph, _sw, _sh;
    private bool _hasPending;

    private readonly bool _continuous;

    /// <summary>continuous: send every frame at the full rate while anyone receives (the live slide, so animations and video
    /// always go out smooth). Otherwise only changed frames plus a once-a-second keepalive.</summary>
    public NdiVideoPump(string name, int frN, int frD, int w, int h, bool continuous = false)
    {
        Sender = new NdiSender(name, clockVideo: true) { Still = !continuous };
        _continuous = continuous;
        _n = frN; _d = frD;
        _sw = _pw = w; _sh = _ph = h;
        _send = GC.AllocateArray<byte>(w * h * 4, pinned: true);
        _pending = GC.AllocateArray<byte>(w * h * 4, pinned: true);
        _thread = new Thread(Loop) { IsBackground = true, Name = "NDI " + name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Publish(IntPtr src, int w, int h, int srcStride)
    {
        lock (_gate)
        {
            int need = w * h * 4;
            if (_pending.Length < need) _pending = GC.AllocateArray<byte>(need, pinned: true);
            fixed (byte* dst = _pending)
            {
                int row = w * 4;
                if (srcStride == row) Buffer.MemoryCopy((void*)src, dst, need, need);
                else for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy((byte*)src + (long)y * srcStride, dst + (long)y * row, row, row);
            }
            _pw = w; _ph = h; _hasPending = true;
            _version++;
        }
        _wake.Set();
    }

    private long _version;
    /// <summary>Goes up with every published frame.</summary>
    public long Version { get { lock (_gate) return _version; } }

    /// <summary>Look at the newest frame (BGRA, stride = w*4) without copying it. Publish waits while this runs: keep it short.</summary>
    public void Peek(Action<IntPtr, int, int> use)
    {
        lock (_gate)
        {
            var buf = _hasPending ? _pending : _send;
            int w = _hasPending ? _pw : _sw, h = _hasPending ? _ph : _sh;
            fixed (byte* p = buf) use((IntPtr)p, w, h);
        }
    }

    public void PublishBlack(int w, int h)
    {
        var black = GC.AllocateArray<byte>(w * h * 4, pinned: true);
        fixed (byte* p = black) Publish((IntPtr)p, w, h, w * 4);
    }

    public (int w, int h) CurrentSize { get { lock (_gate) return (_pw, _ph); } }

    private readonly AutoResetEvent _wake = new(false);

    // Sends a frame only when the picture changed, a receiver just connected, or once a second to keep receivers alive,
    // and nothing at all while nobody receives: a still slide or notes page no longer costs a full encode 30-60 times a second.
    private void Loop()
    {
        int lastConn = 0; long lastSend = 0;
        while (_run)
        {
            bool fresh;
            lock (_gate)
            {
                fresh = _hasPending;
                if (fresh)
                {
                    (_pending, _send) = (_send, _pending);
                    _sw = _pw; _sh = _ph; _hasPending = false;
                }
            }
            int conn = Sender.RawConnections;
            long now = Environment.TickCount64;
            if (conn > 0 && (_continuous || fresh || conn > lastConn || now - lastSend >= 1000))
            {
                fixed (byte* p = _send) Sender.SendVideo((IntPtr)p, _sw, _sh, _sw * 4, _n, _d); // clocked: paces a moving picture at the frame rate
                lastSend = now;
            }
            else _wake.WaitOne(200); // a new frame wakes this at once
            lastConn = conn;
        }
    }

    public void Dispose()
    {
        _run = false;
        _wake.Set();
        _thread.Join(2000);
        Sender.Dispose();
    }
}
