using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CamPlus.Ndi;

namespace CamPlus;

/// <summary>
/// The PHIL dance loop: 240 JPEG frames (8 s at 30 fps, 4 bars at 120 BPM) and its music (8 s, 48 kHz stereo),
/// rendered by tools/phil and shipped as Assets/phil_loop.zip. Both loop seamlessly.
/// </summary>
public sealed class PhilLoop
{
    public int Fps { get; private set; } = 30;
    public int FrameCount => _frames.Length;
    public int SampleRate { get; private set; } = 48000;
    public double Seconds => FrameCount / (double)Fps;
    public short[] Audio { get; private set; } = Array.Empty<short>();     // interleaved stereo
    public int AudioFrames => Audio.Length / 2;
    byte[][] _frames = Array.Empty<byte[]>();

    static PhilLoop? _shared;
    static readonly object Gate = new();
    public static string AssetPath => Path.Combine(AppContext.BaseDirectory, "Assets", "phil_loop.zip");
    public static bool Available => File.Exists(AssetPath);

    /// <summary>Loaded once and shared (≈35 MB of JPEGs; frames are decoded as they're needed).</summary>
    public static PhilLoop Shared
    {
        get
        {
            lock (Gate) return _shared ??= Load(AssetPath);
        }
    }

    static PhilLoop Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The PHIL loop isn't installed (Assets\\phil_loop.zip is missing).", path);
        var p = new PhilLoop();
        using var zip = ZipFile.OpenRead(path);
        using (var meta = zip.GetEntry("loop.json")!.Open())
        {
            var j = JsonDocument.Parse(meta).RootElement;
            p.Fps = j.GetProperty("fps").GetInt32();
            p.SampleRate = j.GetProperty("sampleRate").GetInt32();
        }
        p._frames = zip.Entries.Where(e => e.FullName.StartsWith("frames/")).OrderBy(e => e.FullName)
            .Select(e => { using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); }).ToArray();
        using (var w = zip.GetEntry("loop.wav")!.Open())
        using (var ms = new MemoryStream())
        {
            w.CopyTo(ms);
            var b = ms.ToArray();
            int data = FindChunk(b, "data", out int len);
            var a = new short[len / 2];
            Buffer.BlockCopy(b, data, a, 0, len);
            p.Audio = a;
        }
        return p;
    }

    static int FindChunk(byte[] b, string id, out int len)
    {
        int pos = 12;
        while (pos + 8 <= b.Length)
        {
            string cid = System.Text.Encoding.ASCII.GetString(b, pos, 4);
            int size = BitConverter.ToInt32(b, pos + 4);
            if (cid == id) { len = size; return pos + 8; }
            pos += 8 + size + (size & 1);
        }
        throw new InvalidDataException("No audio data in loop.wav");
    }

    /// <summary>Frame i (wrapped) as top-down BGRA at the requested size.</summary>
    public byte[] Decode(int i, int w, int h)
    {
        var jpg = _frames[((i % FrameCount) + FrameCount) % FrameCount];
        var img = new BitmapImage();
        img.BeginInit();
        img.StreamSource = new MemoryStream(jpg);
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.DecodePixelWidth = w; img.DecodePixelHeight = h;
        img.EndInit();
        img.Freeze();
        BitmapSource src = img.Format == PixelFormats.Bgra32 ? img : new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
        var buf = new byte[w * h * 4];
        src.CopyPixels(buf, w * 4, 0);
        return buf;
    }

    public BitmapSource Thumbnail(int i = 0)
    {
        var img = new BitmapImage();
        img.BeginInit(); img.StreamSource = new MemoryStream(_frames[i]); img.CacheOption = BitmapCacheOption.OnLoad; img.DecodePixelWidth = 640; img.EndInit();
        img.Freeze();
        return img;
    }
}

/// <summary>
/// Sends the PHIL loop as an NDI source: video at the source's frame rate, the music as NDI audio.
/// The audio sample position is the clock, so picture and sound stay locked and loop together.
/// Nothing is sent while nobody is connected.
/// </summary>
public sealed unsafe class PhilSender : IFrameSink, IDisposable
{
    public NdiSender Sender { get; }
    readonly PhilLoop _loop;
    readonly int _w, _h, _n, _d;
    readonly Func<Settings> _settings;
    readonly Thread _thread;
    volatile bool _run = true;

    public PhilSender(string name, int w, int h, int frN, int frD, Func<Settings> settings)
    {
        _loop = PhilLoop.Shared;
        Sender = new NdiSender(name, clockVideo: false);
        _w = w; _h = h; _n = frN; _d = frD; _settings = settings;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Placeholder+ PHIL", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.STA);   // WPF imaging decodes the frames
        _thread.Start();
    }

    public void Publish(IntPtr src, int w, int h, int srcStride) { }   // frames come from the loop itself

    void Loop()
    {
        const int Chunk = 960;                                  // 20 ms of audio
        var audio = GC.AllocateArray<float>(Chunk * 2, pinned: true);
        int rate = _loop.SampleRate, total = _loop.AudioFrames;
        double frameSec = (double)_d / _n;
        long pos = 0;                                           // audio frames sent since start (the master clock)
        double nextVideo = 0;
        int shown = -1; byte[]? pic = null;
        var clock = Stopwatch.StartNew();
        int conn = 0, check = 0;
        while (_run)
        {
            if (--check <= 0) { conn = Sender.RawConnections; check = 10; }
            if (conn == 0)
            {
                // idle: hold position, restart in step when someone connects
                Thread.Sleep(100); clock.Restart(); pos = 0; nextVideo = 0; shown = -1; check = 0;
                continue;
            }
            double t = pos / (double)rate;
            // video frames due up to now
            while (nextVideo <= t + 0.001)
            {
                int idx = (int)Math.Floor(nextVideo * _loop.Fps + 1e-6) % _loop.FrameCount;
                if (idx != shown || pic == null) { pic = _loop.Decode(idx, _w, _h); shown = idx; }
                fixed (byte* p = pic) Sender.SendVideo((IntPtr)p, _w, _h, _w * 4, _n, _d);
                nextVideo += frameSec;
            }
            // audio: music level follows the tone level setting (−20 dBFS default = NDI 1.0 reference)
            var s = _settings();
            float gain = s.ToneEnabled ? (float)(Math.Pow(10, (s.ToneLevelDb + 20) / 20) * Math.Pow(10, (-20 - -12.2) / 20)) : 0f;
            for (int i = 0; i < Chunk; i++)
            {
                long k = (pos + i) % total;
                audio[i] = _loop.Audio[k * 2] / 32768f * gain;
                audio[Chunk + i] = _loop.Audio[k * 2 + 1] / 32768f * gain;
            }
            fixed (float* p = audio) Sender.SendAudio((IntPtr)p, rate, 2, Chunk);
            pos += Chunk;
            double ahead = pos / (double)rate - clock.Elapsed.TotalSeconds;
            if (ahead > 0.04) Thread.Sleep((int)((ahead - 0.02) * 1000));
        }
    }

    public void Dispose()
    {
        _run = false; _thread.Join(1500);
        Sender.Dispose();
    }
}

/// <summary>Saves the test signals as .mp4 files for use without NDI.</summary>
public static class VideoExport
{
    /// <summary>The PHIL loop repeated `loops` times (8 s each) at 1280×720, 30 fps.</summary>
    public static void SavePhil(string path, int loops, IProgress<double>? progress = null)
    {
        var loop = PhilLoop.Shared;
        const int w = 1280, h = 720;
        using var mp4 = new Mp4Writer(path, w, h, loop.Fps, 1, 8000, loop.SampleRate);
        int perFrame = loop.SampleRate / loop.Fps;              // 1600 audio frames per video frame
        var pcm = loop.Audio;
        int total = loop.FrameCount * loops;
        for (int f = 0; f < total; f++)
        {
            mp4.WriteFrame(loop.Decode(f, w, h));
            int a0 = (f % loop.FrameCount) * perFrame;
            mp4.WriteAudio(pcm, a0, perFrame);
            progress?.Report((f + 1) / (double)total);
        }
        mp4.Finish();
    }

    /// <summary>Colour bars with line-up tone (the current pattern, level and ident settings), `seconds` long.</summary>
    public static void SaveBars(string path, Settings s, int seconds, IProgress<double>? progress = null)
    {
        int w = s.Width, h = s.Height, n = s.FrameRateN, d = s.FrameRateD;
        string pattern = s.TestPattern == "phil" ? "smpte" : s.TestPattern;
        byte[]? still = null;
        var t = new Thread(() =>
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                Painter.Bars(dc, w, h, pattern);
                Painter.TestOverlay(dc, w, h, s.TestName, Painter.FormatText(w, h, n, d) + " · 1 kHz", DateTime.Today.AddHours(12), (double)n / d, 0.5, false);
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(v);
            still = new byte[w * h * 4];
            rtb.CopyPixels(still, w * 4, 0);
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();

        const int rate = 48000;
        using var mp4 = new Mp4Writer(path, w, h, n, d, 6000, rate);
        long frames = (long)Math.Round(seconds * (double)n / d);
        double amp = Math.Pow(10, s.ToneLevelDb / 20) * 32767;      // in the file, dBFS is dBFS
        double step = 2 * Math.PI * Math.Clamp(s.ToneFreq, 20, 20000) / rate, ph = 0;
        long written = 0;
        for (long f = 0; f < frames; f++)
        {
            mp4.WriteFrame(still!);
            long until = (long)Math.Round((f + 1) * (double)d / n * rate);
            int count = (int)(until - written);
            var pcm = new short[count * 2];
            for (int i = 0; i < count; i++)
            {
                short v = (short)Math.Round(amp * Math.Sin(ph)); ph += step; if (ph > 2 * Math.PI) ph -= 2 * Math.PI;
                bool leftOff = s.ToneIdent && (written + i) % (rate * 3) < rate / 4;
                pcm[i * 2] = leftOff ? (short)0 : v; pcm[i * 2 + 1] = v;
            }
            if (count > 0) mp4.WriteAudio(pcm, 0, count);
            written = until;
            progress?.Report((f + 1) / (double)frames);
        }
        mp4.Finish();
    }
}
