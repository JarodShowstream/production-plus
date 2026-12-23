using System.Reflection;
using System.Runtime.InteropServices;

namespace PtzPlus.Ndi;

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

