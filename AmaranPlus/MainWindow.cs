using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AmaranPlus;

/// <summary>Small status window: is the amaran app there and answering, and where the control page is. The lights are run from the page.</summary>
public sealed class MainWindow : Window
{
    readonly Rig _rig;
    readonly Server _server;
    readonly TextBlock _amaran = new() { TextWrapping = TextWrapping.Wrap }, _rigText = new() { TextWrapping = TextWrapping.Wrap },
        _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    readonly Button _get, _open;
    bool _busy;

    public MainWindow(Rig rig, Server server, string? serverError)
    {
        _rig = rig; _server = server;
        Title = "Amaran+"; Width = 640; Height = 600; MinWidth = 520;
        Style = (Style)FindResource("DarkWindow");
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/amaranplus.ico"));

        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(Header());

        _get = Btn("Get the amaran app", () => _ = GetAmaran(), accent: true);
        _open = Btn("Start the amaran app", () => { if (AmaranDesktop.Exe() is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); });
        var amaranBtns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), Children = { _get, _open } };
        root.Children.Add(Card("amaran desktop app", new StackPanel { Children = { _amaran, amaranBtns } },
            "Amaran+ controls the lights through the free amaran desktop app. Pair each light once in that app (not Sidus Link), then leave it running in the background."));

        var url = $"http://localhost:{server.Port}";
        var page = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), Children = { Btn("Open the control page", () => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), accent: true) } };
        var others = string.Join("   ", LanIps().Select(ip => $"http://{ip}:{server.Port}"));
        root.Children.Add(Card("Lights", new StackPanel { Children = { _rigText, page } },
            "Add lights, make groups and presets, and run the master on the control page. Other computers and phones on this network can open it too" + (others.Length > 0 ? ": " + others : ".") +
            $" In Companion, add the Production+ module and turn on Amaran+ (port {server.Port})."));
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
        bool running = AmaranDesktop.Running(), installed = running || AmaranDesktop.Exe() != null;
        _amaran.Text = _rig.Link.Connected ? $"Connected ({_rig.Link.ConnectedUrl})."
            : running ? "The amaran app is running but isn't answering yet. Amaran+ keeps trying every 3 seconds."
            : installed ? "The amaran app isn't running. Start it and leave it open."
            : "The amaran app isn't installed on this PC.";
        _amaran.Foreground = Res(_rig.Link.Connected ? "Live" : "Warn");
        _get.Visibility = installed || _busy ? Visibility.Collapsed : Visibility.Visible;
        _open.Visibility = installed && !running ? Visibility.Visible : Visibility.Collapsed;
        var (added, waiting, groups, presets, master, blackout) = _rig.Summary();
        _rigText.Text = $"{added} light{(added == 1 ? "" : "s")} added" + (waiting > 0 ? $", {waiting} more found in the amaran app" : "") +
            $" · {groups} group{(groups == 1 ? "" : "s")} · {presets} preset{(presets == 1 ? "" : "s")} · master {Math.Round(master)}%" + (blackout ? " (blackout)" : "") +
            (_server.ClientCount > 0 ? $" · {_server.ClientCount} connected" : "");
    }

    async Task GetAmaran()
    {
        if (!Ask($"Download the amaran desktop app from amaran's own site (about {AmaranDesktop.ApproxMb} MB) and open its installer?\n\nYou accept amaran's terms in their installer.")) return;
        _busy = true; Refresh();
        try
        {
            var file = await AmaranDesktop.Download(new Progress<double>(p => Say($"Downloading the amaran app… {p:P0}", "Dim")));
            var signer = AmaranDesktop.Signer(file);
            if (signer == null) { File.Delete(file); Say("The download isn't validly signed, so it wasn't opened.", "Bad"); return; }
            Say("Downloaded. Signed by " + signer, "Dim");
            if (!Ask($"The amaran installer is signed by:\n{signer}\n\nOpen it now?")) return;
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            Say("Finish the amaran installer, start the app, and pair your lights in it.", "Live");
        }
        catch (Exception ex) { Say("Couldn't get the amaran app: " + ex.Message, "Bad"); }
        finally { _busy = false; Refresh(); }
    }

    static IEnumerable<string> LanIps()
    {
        try { return Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).Select(a => a.ToString()).Take(3); }
        catch { return Array.Empty<string>(); }
    }

    FrameworkElement Header()
    {
        var h = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var logo = new Image { Source = new BitmapImage(new Uri("pack://application:,,,/Assets/amaranplus_256.png")), Width = 44, Height = 44, Margin = new Thickness(0, 0, 14, 0) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        DockPanel.SetDock(logo, Dock.Left); h.Children.Add(logo);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(new Showstream.Theming.SettingsMenu { App = "Amaran+", Folder = "AmaranPlus" });
        right.Children.Add(new Showstream.Theming.ThemeToggle());
        var mark = new System.Windows.Shapes.Rectangle { Width = 59.7, Height = 22, Opacity = 0.55, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            OpacityMask = new ImageBrush(new BitmapImage(new Uri("pack://application:,,,/Assets/showstream-white.png"))) { Stretch = Stretch.Uniform } };
        mark.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Text");
        right.Children.Add(mark);
        DockPanel.SetDock(right, Dock.Right); h.Children.Add(right);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "Amaran+", Style = (Style)FindResource("H1"), FontSize = 30 });
        title.Children.Add(new TextBlock { Text = "amaran lights with groups, blended presets and a master, from any browser or Companion", Foreground = Res("Dim"), FontSize = 12 });
        h.Children.Add(title);
        return h;
    }

    bool Ask(string msg) => MessageBox.Show(this, msg, "Amaran+", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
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

/// <summary>The official amaran desktop app: found, downloaded from amaran's own link (never bundled), signature checked.</summary>
public static class AmaranDesktop
{
    public const string Url = "https://s3.sidus.link/amaranDesktop/amaran-windows-x86_64-signed.exe";
    public const int ApproxMb = 760;

    public static bool Running() => Process.GetProcesses().Any(p => p.ProcessName.Contains("amaran", StringComparison.OrdinalIgnoreCase) && !p.ProcessName.Contains("plus", StringComparison.OrdinalIgnoreCase));

    /// <summary>The installed app's exe, from its Apps &amp; features entry.
    /// shortcut: guessed from the usual uninstall-key fields, not yet checked against a real amaran install; confirm on the first PC that has it.</summary>
    public static string? Exe()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var path in new[] { @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            using var root = hive.OpenSubKey(path);
            if (root == null) continue;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name);
                var dn = k?.GetValue("DisplayName") as string ?? "";
                if (!dn.Contains("amaran", StringComparison.OrdinalIgnoreCase) || dn.Contains('+')) continue;
                var icon = (k!.GetValue("DisplayIcon") as string ?? "").Split(',')[0].Trim('"');
                if (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(icon) && !Path.GetFileName(icon).StartsWith("unins", StringComparison.OrdinalIgnoreCase)) return icon;
                if (k.GetValue("InstallLocation") is string dir && Directory.Exists(dir))
                    if (Directory.GetFiles(dir, "*amaran*.exe").FirstOrDefault(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase)) is { } exe) return exe;
            }
        }
        return null;
    }

    public static async Task<string> Download(IProgress<double> progress)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AmaranPlus");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "amaran-windows-x86_64-signed.exe");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        using var resp = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0, got = 0;
        await using (var src = await resp.Content.ReadAsStreamAsync())
        await using (var dst = File.Create(file))
        {
            var buf = new byte[1 << 16]; int n;
            while ((n = await src.ReadAsync(buf)) > 0) { await dst.WriteAsync(buf.AsMemory(0, n)); got += n; if (total > 0) progress.Report(got / (double)total); }
        }
        if (total > 0 && new FileInfo(file).Length != total) { File.Delete(file); throw new InvalidDataException("the download was incomplete; try again"); }
        return file;
    }

    /// <summary>Who signed the file, or null if Windows doesn't trust its signature.</summary>
    public static string? Signer(string file)
    {
        if (!Trusted(file)) return null;
#pragma warning disable SYSLIB0057
        try { return System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(file).Subject; } catch { return null; }
#pragma warning restore SYSLIB0057
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileInfoW { public int cbStruct; public string path; public IntPtr hFile, known; }
    [StructLayout(LayoutKind.Sequential)]
    struct TrustData { public int cbStruct; public IntPtr policy, sip; public int ui, revocation, choice; public IntPtr file; public int action; public IntPtr state; public IntPtr url; public int prov, context; public IntPtr sig; }
    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)] static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);

    static bool Trusted(string path)
    {
        var fi = new FileInfoW { cbStruct = Marshal.SizeOf<FileInfoW>(), path = path };
        var pfi = Marshal.AllocHGlobal(fi.cbStruct);
        try
        {
            Marshal.StructureToPtr(fi, pfi, false);
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");   // WINTRUST_ACTION_GENERIC_VERIFY_V2
            var d = new TrustData { cbStruct = Marshal.SizeOf<TrustData>(), ui = 2 /*none*/, revocation = 0, choice = 1 /*file*/, file = pfi, action = 1 /*verify*/ };
            int r = WinVerifyTrust(new IntPtr(-1), ref action, ref d);
            d.action = 2; WinVerifyTrust(new IntPtr(-1), ref action, ref d);   // close the state
            return r == 0;
        }
        finally { Marshal.DestroyStructure<FileInfoW>(pfi); Marshal.FreeHGlobal(pfi); }
    }
}
