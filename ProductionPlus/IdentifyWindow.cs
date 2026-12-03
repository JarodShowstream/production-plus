using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProductionPlus;

/// <summary>This PC's name in big letters on every monitor for 5 s. Click-through, and never takes focus from a running show.</summary>
public sealed class IdentifyWindow : Window
{
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);

    private IdentifyWindow(System.Drawing.Rectangle screen)
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ShowActivated = false; ShowInTaskbar = false; Topmost = true; Focusable = false; IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.Manual;
        Content = new Viewbox
        {
            Stretch = Stretch.Uniform, MaxHeight = 260, Margin = new Thickness(60),
            Child = new Border { Background = new SolidColorBrush(Color.FromArgb(235, 16, 17, 19)), BorderBrush = new SolidColorBrush(Color.FromRgb(250, 220, 30)), BorderThickness = new Thickness(5),
                CornerRadius = new CornerRadius(14), Padding = new Thickness(44, 18, 44, 22),
                Child = new TextBlock { Text = Environment.MachineName, FontSize = 110, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Bahnschrift"), Foreground = new SolidColorBrush(Color.FromRgb(250, 220, 30)) } }
        };
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x20 | 0x80);      // NOACTIVATE | TRANSPARENT | TOOLWINDOW
            SetWindowPos(h, new IntPtr(-1), screen.X, screen.Y, screen.Width, screen.Height, 0x0010);   // physical pixels, no activate
        };
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        t.Tick += (_, _) => { t.Stop(); Close(); };
        Loaded += (_, _) => t.Start();
    }

    public static void ShowAll()
    {
        if (Application.Current.Windows.OfType<IdentifyWindow>().Any()) return;
        foreach (var s in System.Windows.Forms.Screen.AllScreens) new IdentifyWindow(s.Bounds).Show();
    }
}
