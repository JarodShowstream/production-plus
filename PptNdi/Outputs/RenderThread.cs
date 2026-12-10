using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PptNdi.Outputs;

/// <summary>Dedicated STA thread with its own WPF dispatcher for off-screen rendering.</summary>
public sealed class RenderThread : IDisposable
{
    public Dispatcher Dispatcher { get; }
    private readonly Thread _thread;

    public RenderThread(string name)
    {
        Dispatcher? d = null;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() => { d = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); })
        { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        Dispatcher = d!;
    }

    public void Dispose()
    {
        Dispatcher.InvokeShutdown();
        _thread.Join(2000);
    }
}

/// <summary>Renders a DrawingVisual into a BGRA buffer.</summary>
public sealed class OffscreenSurface
{
    public int Width { get; }
    public int Height { get; }
    public RenderTargetBitmap Bitmap { get; }
    public byte[] Buffer { get; }

    public OffscreenSurface(int w, int h)
    {
        Width = w; Height = h;
        Bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        Buffer = GC.AllocateArray<byte>(w * h * 4, pinned: true);
    }

    public unsafe void Render(Visual v, Ndi.NdiVideoPump pump)
    {
        Draw(v);
        fixed (byte* p = Buffer) pump.Publish((IntPtr)p, Width, Height, Width * 4);
    }

    /// <summary>Render into Buffer without sending it anywhere.</summary>
    public void Draw(Visual v)
    {
        Bitmap.Clear();
        Bitmap.Render(v);
        Bitmap.CopyPixels(Buffer, Width * 4, 0);
    }

    public static FormattedText Text(string s, double size, Brush brush, string font = "Segoe UI", FontWeight? weight = null) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily(font), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, 1.0);
}
