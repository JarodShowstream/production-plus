using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PptNdi.Ndi;

/// <summary>Hidden diagnostic: CamPlus.exe --grab "SOURCE" out.png — receives one frame (and a few seconds of audio) from an NDI source.</summary>
internal static unsafe class Grab
{
    [DllImport("Processing.NDI.Lib.x64.dll")] static extern void NDIlib_recv_free_video_v2(IntPtr p, IntPtr video);

    public static string Run(string source, string outPng)
    {
        if (!NdiLib.Initialize(out var err)) return err;
        // resolve the full "MACHINE (NAME)" source name
        string full = source;
        for (int i = 0; i < 40; i++)
        {
            var hit = NdiFinder.Sources().FirstOrDefault(s => s.EndsWith("(" + source + ")", StringComparison.OrdinalIgnoreCase));
            if (hit != null) { full = hit; break; }
            Thread.Sleep(100);
        }
        IntPtr name = Marshal.StringToCoTaskMemUTF8(full);
        var c = new NdiRecvCreateV3 { source_to_connect_to = new NdiSource { p_ndi_name = name }, color_format = 0, bandwidth = 100, allow_video_fields = 0 };
        IntPtr recv = NdiLib.NDIlib_recv_create_v3(ref c);
        IntPtr vf = Marshal.AllocHGlobal(Marshal.SizeOf<NdiVideoFrameV2>());
        string video = "no video", audio = "no audio";
        int frames = 0, changed = 0; ulong lastHash = 0; double peakL = 0, peakR = 0; long samples = 0, leftZero = 0; int rate = 0;
        var t0 = DateTime.UtcNow; DateTime tFirst = t0, tLast = t0; DateTime aFirst = default, aLast = default;
        try
        {
            while ((DateTime.UtcNow - t0).TotalSeconds < 8)
            {
                var af = new NdiAudioFrameV2();
                int type = NdiLib.NDIlib_recv_capture_v2(recv, vf, ref af, IntPtr.Zero, 500);
                if (type == 1)
                {
                    var f = Marshal.PtrToStructure<NdiVideoFrameV2>(vf);
                    frames++; if (frames == 1) tFirst = DateTime.UtcNow; tLast = DateTime.UtcNow;
                    {   // hash a vertical strip to count frames whose picture actually changed
                        ulong hsh = 1469598103934665603UL;
                        byte* px = (byte*)f.p_data;
                        for (int yy = 0; yy < f.yres; yy += 2) for (int xx = f.xres / 4; xx < f.xres * 3 / 4; xx += 37)
                        { hsh ^= *(uint*)(px + (long)yy * f.line_stride_in_bytes + xx * 4); hsh *= 1099511628211UL; }
                        if (frames > 1 && hsh != lastHash) changed++;
                        lastHash = hsh;
                    }
                    video = $"{f.xres}x{f.yres} @ {f.frame_rate_N}/{f.frame_rate_D}";
                    if (frames == 2)
                    {
                        var bmp = BitmapSource.Create(f.xres, f.yres, 96, 96, PixelFormats.Bgr32, null, f.p_data, f.line_stride_in_bytes * f.yres, f.line_stride_in_bytes);
                        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
                        using var fs = File.Create(outPng); enc.Save(fs);
                        video = $"{f.xres}x{f.yres} @ {f.frame_rate_N}/{f.frame_rate_D}";
                    }
                    NDIlib_recv_free_video_v2(recv, vf);
                }
                else if (type == 2)
                {
                    rate = af.sample_rate;
                    float* l = (float*)af.p_data, r = af.no_channels > 1 ? (float*)(af.p_data + af.channel_stride_in_bytes) : l;
                    for (int i = 0; i < af.no_samples; i++)
                    {
                        peakL = Math.Max(peakL, Math.Abs(l[i])); peakR = Math.Max(peakR, Math.Abs(r[i]));
                        if (l[i] == 0 && r[i] != 0) leftZero++;
                    }
                    if (samples == 0) aFirst = DateTime.UtcNow; aLast = DateTime.UtcNow; samples += af.no_samples;
                    audio = $"{af.no_channels}ch {rate} Hz";
                    NdiLib.NDIlib_recv_free_audio_v2(recv, ref af);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(vf);
            NdiLib.NDIlib_recv_destroy(recv);
            Marshal.FreeCoTaskMem(name);
        }
        double secs = Math.Max(0.001, (tLast - tFirst).TotalSeconds);
        double asecs = Math.Max(0.001, (aLast - aFirst).TotalSeconds);
        return $"{full}: video {video}, {frames} frames in {secs:0.0}s ({(frames > 1 ? (frames - 1) / secs : 0):0.00} fps, {changed} changed = {changed / secs:0.0} new pictures/s); audio {audio}, {samples} samples " +
               $"({(rate > 0 ? samples / (double)rate : 0):0.00}s audio over {asecs:0.00}s wall), peak L {peakL:0.000} R {peakR:0.000}, left-only-silent {leftZero} samples";
    }
}
