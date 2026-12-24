using System.Text;
using System.Windows;

namespace CablesPlus;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // hidden check: CablesPlus.exe --scan out.txt  writes what it found and what each button would change, and changes nothing
        if (e.Args.Length >= 2 && e.Args[0] == "--scan")
        {
            try { File.WriteAllText(e.Args[1], Report(Cables.Scan())); } catch (Exception ex) { File.WriteAllText(e.Args[1], ex.ToString()); }
            Shutdown(); return;
        }
        Showstream.Theming.ThemeManager.Init(this);
        DispatcherUnhandledException += (_, x) => { x.Handled = true; MessageBox.Show(x.Exception.Message, "Cables+"); if (MainWindow is not { IsVisible: true }) Shutdown(1); };
        base.OnStartup(e);
        var w = new MainWindow();
        // hidden check: --shot out.png  draws the window off screen, without focus, and quits
        if (e.Args.Length >= 2 && e.Args[0] == "--shot")
        {
            w.ShowActivated = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -20000; w.ShowInTaskbar = false;
            w.ContentRendered += (_, _) => w.Dispatcher.BeginInvoke(() =>
            {
                var el = (FrameworkElement)w.Content;
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)el.ActualWidth, (int)el.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                var bg = new System.Windows.Media.DrawingVisual();
                using (var dc = bg.RenderOpen()) dc.DrawRectangle(w.Background, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                bmp.Render(bg); bmp.Render(el);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using (var f = File.Create(e.Args[1])) enc.Save(f);
                Shutdown();
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        w.Show();
    }

    public static string Report(List<Endpoint> eps)
    {
        var sb = new StringBuilder();
        foreach (var x in eps)
            sb.AppendLine($"{(x.IsCable ? x.Letter : "-")} {(x.IsInput ? "in " : "out")} {x.State,-10} {x.Rate,6} {x.Bits,2}bit {x.Channels}ch | {x.Name} | {x.Adapter} | {x.ParentInstance} | icon {x.Icon}" +
                (x.IsCable ? $" | name {(x.NameOk ? "ok" : "-> " + x.WantName)}{(x.OldPin ? " | old Cables+ icon" : "")}" : x.State == NAudio.CoreAudioApi.DeviceState.Active ? " | STRAY plugged in" : " | STRAY unplugged"));
        sb.AppendLine("drivers: " + string.Join(", ", Cables.Drivers(eps).Select(kv => kv.Key + "=" + kv.Value)));
        foreach (var l in Cables.Order) sb.AppendLine($"VB panel {l}: {Cables.VbPanel(l) ?? "none"}");
        // self-check of the format patch: 44.1k 16-bit stereo → 48k keeps bits and block, fixes bytes/sec
        var wfx = new byte[18]; BitConverter.GetBytes((ushort)1).CopyTo(wfx, 0); BitConverter.GetBytes((ushort)2).CopyTo(wfx, 2); BitConverter.GetBytes(44100).CopyTo(wfx, 4);
        BitConverter.GetBytes(176400).CopyTo(wfx, 8); BitConverter.GetBytes((ushort)4).CopyTo(wfx, 12); BitConverter.GetBytes((ushort)16).CopyTo(wfx, 14);
        var f = Cables.WithRate(wfx, 48000);
        // self-check of the name rule: a cable's own names stay (including a second playback side's), the other side's or another cable's don't
        bool names = Cables.NameFits("A", true, "CABLE-A Input") && Cables.NameFits("A", true, "CABLE-A In 16 Ch") && Cables.NameFits("M", true, "CABLE In 16 Ch") && !Cables.NameFits("A", true, "CABLE-B Input")
            && !Cables.NameFits("A", true, "CABLE-A Output") && !Cables.NameFits("A", true, "Line In") && Cables.NameFits("M", true, "CABLE Input")
            && !Cables.NameFits("M", true, "CABLE-A Input") && Cables.NameFits("M", false, "CABLE Output") && !Cables.NameFits("M", false, "CABLE Input");
        sb.AppendLine("names: " + (names ? "PASS" : "FAIL"));
        sb.AppendLine("withrate: " + (Cables.Format(f) == (48000, 16, 2) && BitConverter.ToInt32(f, 8) == 192000 && Cables.Format(wfx).Rate == 44100 ? "PASS" : "FAIL"));
        return sb.ToString();
    }
}
