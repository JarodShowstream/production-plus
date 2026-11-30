using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CaptionsPlus.Ndi;

/// <summary>
/// Hidden diagnostic: CaptionsPlus.exe --grab "SOURCE" out.png [seconds]. Receives the source in BGRA (alpha kept),
/// saves the last frame as a PNG with transparency and reports frame timing and alpha statistics.
/// </summary>
internal static unsafe class Grab
{
    [DllImport("Processing.NDI.Lib.x64.dll")] static extern void NDIlib_recv_free_video_v2(IntPtr p, IntPtr video);

    public static string Run(string source, string outPng, double seconds)
    {
        if (!NdiLib.Initialize(out var err)) return err;
        string full = source;
        for (int i = 0; i < 50; i++)
        {
            var hit = NdiFinder.Sources().FirstOrDefault(s => s.EndsWith("(" + source + ")", StringComparison.OrdinalIgnoreCase));
            if (hit != null) { full = hit; break; }
            Thread.Sleep(100);
        }
        IntPtr name = Marshal.StringToCoTaskMemUTF8(full);
        // color_format 0 = BGRX_BGRA: frames with alpha arrive as BGRA
        var c = new NdiRecvCreateV3 { source_to_connect_to = new NdiSource { p_ndi_name = name }, color_format = 0, bandwidth = 100, allow_video_fields = 0 };
        IntPtr recv = NdiLib.NDIlib_recv_create_v3(ref c);
        IntPtr vf = Marshal.AllocHGlobal(Marshal.SizeOf<NdiVideoFrameV2>());
        var times = new List<double>();
        string video = "no video", alpha = "";
        var t0 = DateTime.UtcNow;
        byte[]? last = null; int lw = 0, lh = 0, lstride = 0;
        try
        {
            while ((DateTime.UtcNow - t0).TotalSeconds < seconds)
            {
                var af = new NdiAudioFrameV2();
                int type = NdiLib.NDIlib_recv_capture_v2(recv, vf, ref af, IntPtr.Zero, 200);
                if (type == 1)
                {
                    var f = Marshal.PtrToStructure<NdiVideoFrameV2>(vf);
                    times.Add((DateTime.UtcNow - t0).TotalSeconds);
                    string four = new string(new[] { (char)(f.FourCC & 0xFF), (char)((f.FourCC >> 8) & 0xFF), (char)((f.FourCC >> 16) & 0xFF), (char)(f.FourCC >> 24) });
                    video = $"{f.xres}x{f.yres} {four} @ {f.frame_rate_N}/{f.frame_rate_D}";
                    lw = f.xres; lh = f.yres; lstride = f.line_stride_in_bytes;
                    last ??= new byte[lstride * lh];
                    if (last.Length != lstride * lh) last = new byte[lstride * lh];
                    Marshal.Copy(f.p_data, last, 0, last.Length);
                    NDIlib_recv_free_video_v2(recv, vf);
                }
                else if (type == 2) NdiLib.NDIlib_recv_free_audio_v2(recv, ref af);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(vf);
            NdiLib.NDIlib_recv_destroy(recv);
            Marshal.FreeCoTaskMem(name);
        }
        if (last != null)
        {
            long transparent = 0, opaque = 0, partial = 0;
            for (int y = 0; y < lh; y++)
                for (int x = 0; x < lw; x++)
                {
                    byte a = last[y * lstride + x * 4 + 3];
                    if (a == 0) transparent++; else if (a == 255) opaque++; else partial++;
                }
            double n = (double)lw * lh;
            alpha = $"; alpha: {transparent / n:P1} clear, {opaque / n:P2} solid, {partial / n:P2} partial";
            var bmp = BitmapSource.Create(lw, lh, 96, 96, PixelFormats.Bgra32, null, last, lstride);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(outPng); enc.Save(fs);
        }
        string gaps = times.Count > 1 ? string.Join(" ", times.Zip(times.Skip(1), (a, b) => ((b - a) * 1000).ToString("0"))) : "";
        return $"{full}: {video}, {times.Count} frames in {seconds:0.0}s ({times.Count / seconds:0.00} fps){alpha}; gaps ms: {gaps}";
    }
}
