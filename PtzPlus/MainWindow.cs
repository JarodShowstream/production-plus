using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PtzPlus;

/// <summary>Small status window: how many cameras and pictures, and where the control page is. Matching is done on the page.</summary>
public sealed class MainWindow : Window
{
    readonly Rig _rig;
    readonly Server _server;
    readonly TextBlock _rigText = new() { TextWrapping = TextWrapping.Wrap },
        _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };

    public MainWindow(Rig rig, Server server, string? serverError)
    {
        _rig = rig; _server = server;
        Title = "PTZ+"; Width = 640; Height = 460; MinWidth = 520;
        Style = (Style)FindResource("DarkWindow");
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/ptzplus.ico"));

        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(Header());
        var url = $"http://localhost:{server.Port}";
        var page = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), Children = { Btn("Open the control page", () => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), accent: true) } };
        var others = string.Join("   ", LanIps().Select(ip => $"http://{ip}:{server.Port}"));
        root.Children.Add(Card("Cameras", new StackPanel { Children = { _rigText, page } },
            "Add the cameras, pick a reference camera and press Match on the control page. Point the cameras at the same thing first: the closer the shots, the better the match. " +
            "Other computers on this network can open the page too" + (others.Length > 0 ? ": " + others : ".")));
        root.Children.Add(_status);
        if (serverError != null) Say(serverError, "Bad");
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) => Refresh();
        t.Start();
        Refresh();
    }

    void Refresh()
    {
        var (cams, pictures, reference, step) = _rig.Summary();
        _rigText.Text = $"{cams} camera{(cams == 1 ? "" : "s")} · {pictures} showing a picture" + (reference != "" ? $" · reference: {reference}" : "") +
            (step != "" ? $" · {step}" : "") + (_server.ClientCount > 0 ? $" · {_server.ClientCount} connected" : "");
    }

    static IEnumerable<string> LanIps()
    {
        try { return Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).Select(a => a.ToString()).Take(3); }
        catch { return Array.Empty<string>(); }
    }

    FrameworkElement Header()
    {
        var h = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var logo = new Image { Source = new BitmapImage(new Uri("pack://application:,,,/Assets/ptzplus_256.png")), Width = 44, Height = 44, Margin = new Thickness(0, 0, 14, 0) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        DockPanel.SetDock(logo, Dock.Left); h.Children.Add(logo);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(new Showstream.Theming.SettingsMenu { App = "PTZ+", Folder = "PtzPlus" });
        right.Children.Add(new Showstream.Theming.ThemeToggle());
        var mark = new System.Windows.Shapes.Rectangle { Width = 59.7, Height = 22, Opacity = 0.55, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            OpacityMask = new ImageBrush(new BitmapImage(new Uri("pack://application:,,,/Assets/showstream-white.png"))) { Stretch = Stretch.Uniform } };
        mark.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Text");
        right.Children.Add(mark);
        DockPanel.SetDock(right, Dock.Right); h.Children.Add(right);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "PTZ+", Style = (Style)FindResource("H1"), FontSize = 30 });
        title.Children.Add(new TextBlock { Text = "Match the colour of your PTZ cameras: Canon, Fomako and BirdDog", Foreground = Res("Dim"), FontSize = 12 });
        h.Children.Add(title);
        return h;
    }

    bool Ask(string msg) => MessageBox.Show(this, msg, "PTZ+", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    void Say(string msg, string colour) { _status.Text = msg; _status.Foreground = Res(colour); }
    Brush Res(string key) => (Brush)FindResource(key);

    Button Btn(string text, Action act, bool accent = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6) };
        if (accent) b.Style = (Style)FindResource("AccentButton");
        b.Click += (_, _) => { try { act(); } catch (Exception ex) { Say(ex.Message, "Bad"); } };
        return b;
    }

    Border Card(string title, UIElement body, string? hint)
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Section"), Margin = new Thickness(0, 0, 0, 10) });
        s.Children.Add(body);
        if (hint != null) s.Children.Add(new TextBlock { Text = hint, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 10, 0, 0) });
        return new Border { Style = (Style)FindResource("CardStyle"), Child = s, Margin = new Thickness(0, 0, 0, 12) };
    }
}
