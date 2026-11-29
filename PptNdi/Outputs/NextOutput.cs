using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PptNdi.Ndi;
using PptNdi.Ppt;

namespace PptNdi.Outputs;

/// <summary>Full-screen "Next slide" NDI output.</summary>
public sealed class NextOutput : IDisposable
{
    private readonly RenderThread _rt;
    private readonly NdiVideoPump _pump;
    private OffscreenSurface? _surface;
    private readonly int _w, _h;
    private readonly string _name;
    public int Connections => _pump.Sender.Connections;
    public string Info { get; private set; } = "Idle";

    public NextOutput(Settings s, RenderThread rt)
    {
        _rt = rt; _w = s.OutputWidth; _h = s.OutputHeight; _name = s.NextName;
        var (n, d) = Settings.ParseFps(s.StaticFps);
        _pump = new NdiVideoPump(s.NextName, n, d, _w, _h);
        Update(new NextSlideInfo(null, false, 0)); // start on the branded still
    }

    public void Update(NextSlideInfo info) => _rt.Dispatcher.InvokeAsync(() =>
    {
        try { Render(info); } catch (Exception ex) { Info = "Error: " + ex.Message; }
    });

    private void Render(NextSlideInfo info)
    {
        _surface ??= new OffscreenSurface(_w, _h);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, _w, _h));
            if (info.ImagePath != null && File.Exists(info.ImagePath))
            {
                var bmp = new BitmapImage();
                using (var fs = File.OpenRead(info.ImagePath))
                {
                    bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = fs; bmp.EndInit();
                }
                bmp.Freeze();
                double scale = Math.Min((double)_w / bmp.PixelWidth, (double)_h / bmp.PixelHeight);
                double iw = bmp.PixelWidth * scale, ih = bmp.PixelHeight * scale;
                dc.DrawImage(bmp, new Rect((_w - iw) / 2, (_h - ih) / 2, iw, ih));
                Info = $"Slide {info.SlideIndex}";
            }
            else if (info.IsEnd)
            {
                var ft = OffscreenSurface.Text("End of slide show", _h * 0.06, Brushes.Gray);
                dc.DrawText(ft, new Point((_w - ft.Width) / 2, (_h - ft.Height) / 2));
                Info = "End of show";
            }
            else { Placeholder.Draw(dc, _w, _h, "Next Slide", "Waiting for PowerPoint", _name); Info = "Waiting for PowerPoint"; }
        }
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        _surface.Render(dv, _pump);
    }

    public void Dispose() => _pump.Dispose();
}
