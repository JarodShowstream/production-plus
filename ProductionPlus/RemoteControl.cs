using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace ProductionPlus;

/// <summary>
/// The agent keeps Remote+ (RemotePlus\RemotePlus.exe, built from RemotePlus/; its own server and web page run on the shop PC)
/// running on this PC, unless Remote+ is switched off here (Shift + right-click the tray icon). While someone has control,
/// a banner says so on this PC's main screen. Settings: remote.json { "server": "https://…", "off": false } and remote-token.txt in Suite.DataDir.
/// </summary>
public static class RemoteControl
{
    public const int StatusPort = 47215;   // RemotePlus.exe's default: GET http://127.0.0.1:47215/ gives { "control": bool, "controlBy": ["name"], "viewers": [...] }
    private const string ProcName = "RemotePlus";
    public sealed record Config(string? Server = null, bool Off = false);

    private static string Exe => Path.Combine(AppContext.BaseDirectory, "RemotePlus", ProcName + ".exe");
    private static string ConfigPath => Path.Combine(Suite.DataDir, "remote.json");
    private static string TokenPath => Path.Combine(Suite.DataDir, "remote-token.txt");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMilliseconds(800) };
    private static DateTime _lastStart;

    public static Config Load()
    {
        try { return JsonSerializer.Deserialize<Config>(File.ReadAllText(ConfigPath), Agent.Json) ?? new(); }
        catch { return new(); }
    }

    public static void SetOff(bool off)
    {
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Load() with { Off = off }, Agent.Json));
        if (off) Kill();
    }

    public static bool HasKey => File.Exists(TokenPath);

    // The admin-prompt helper (RemotePlus\install-agent.ps1): a SYSTEM task runs Remote+ from Program Files so it can see and
    // answer admin prompts and the login screen. While it is installed, Production+ leaves starting and stopping Remote+ to it.
    private static string HelperExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ShowStream", "RemotePlus", ProcName + ".exe");
    public static bool Helper => File.Exists(HelperExe);
    public static bool HelperStale => Helper && File.Exists(Exe) && File.GetLastWriteTimeUtc(HelperExe) != File.GetLastWriteTimeUtc(Exe);

    /// <summary>Installs, updates (with the saved server and key) or removes the helper. One admin prompt; false if they said No or it failed.</summary>
    public static async Task<bool> InstallHelper(bool remove)
    {
        var c = Load();
        if (!remove && (string.IsNullOrWhiteSpace(c.Server) || c.Server.Contains('"') || !HasKey)) return false;
        var script = Path.Combine(Path.GetDirectoryName(Exe)!, "install-agent.ps1");
        var args = remove ? "-Uninstall" : $"-Server \"{c.Server}\" -TokenFile \"{TokenPath}\"";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\" {args}")
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p == null) return false;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }   // they clicked No
    }

    /// <summary>Saves the server and (if given) a new key, turns Remote+ on and restarts it so it connects with them.</summary>
    public static void Setup(string server, string? key)
    {
        if (!string.IsNullOrWhiteSpace(key)) File.WriteAllText(TokenPath, key.Trim());
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Load() with { Server = server, Off = false }, Agent.Json));
        Kill();
        _lastStart = DateTime.MinValue;
    }

    /// <summary>RemotePlus.exe's own status (null when it isn't running).</summary>
    public static async Task<JsonDocument?> Status()
    {
        try { return JsonDocument.Parse(await Http.GetStringAsync($"http://127.0.0.1:{StatusPort}/")); }
        catch { return null; }
    }

    private static void Kill()
    {
        // the whole tree, so its ffmpeg goes too; this also ends anyone's session on the spot
        foreach (var p in Process.GetProcessesByName(ProcName)) using (p) try { p.Kill(true); } catch { }
    }

    private static bool Running()
    {
        var ps = Process.GetProcessesByName(ProcName);
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }

    /// <summary>Runs for the agent's lifetime. Local (tests): the banner is drawn off screen.</summary>
    public static async Task Run(bool local)
    {
        while (true)
        {
            (string Who, bool Control)? who = null;
            try
            {
                var c = Load();
                if (c.Off) Kill();
                else if (Helper) who = await Watchers();
                else if (File.Exists(Exe) && !string.IsNullOrWhiteSpace(c.Server) && File.Exists(TokenPath))
                {
                    // a crash is restarted, but at most every 10 s
                    if (!Running() && DateTime.UtcNow - _lastStart > TimeSpan.FromSeconds(10))
                    {
                        _lastStart = DateTime.UtcNow;
                        var si = new ProcessStartInfo(Exe) { WorkingDirectory = Path.GetDirectoryName(Exe)!, UseShellExecute = false, CreateNoWindow = true };
                        foreach (var a in new[] { "--server", c.Server!, "--token-file", TokenPath, "--log", Path.Combine(Suite.DataDir, "remoteplus.log") }) si.ArgumentList.Add(a);
                        Process.Start(si)?.Dispose();
                    }
                    who = await Watchers();
                }
            }
            catch (Exception ex) { App.LogError(ex); }
            await Application.Current.Dispatcher.InvokeAsync(() => ControlBanner.Set(who, local));
            await Task.Delay(1500);
        }
    }

    /// <summary>Who is watching (Control false) or controlling (true) right now ("" if no names), or null if nobody is or it doesn't answer.</summary>
    private static async Task<(string Who, bool Control)?> Watchers()
    {
        try
        {
            using var d = JsonDocument.Parse(await Http.GetStringAsync($"http://127.0.0.1:{StatusPort}/"));
            static string Names(JsonElement r, string key) => r.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Array
                ? string.Join(" and ", n.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).Distinct()) : "";
            var root = d.RootElement;
            if (root.TryGetProperty("control", out var c) && c.ValueKind == JsonValueKind.True) return (Names(root, "controlBy"), true);
            if (root.TryGetProperty("viewers", out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0) return (Names(root, "viewers"), false);
            return null;
        }
        catch { return null; }
    }
}

/// <summary>Tray → "Remote+ setup…": the server address and the key the Remote+ server printed when it was installed.</summary>
public sealed class RemoteSetupWindow : Window
{
    private static RemoteSetupWindow? _open;
    private readonly TextBox _server = new() { Width = 380, Padding = new Thickness(4, 3, 4, 3) };
    private readonly PasswordBox _key = new() { Width = 380, Padding = new Thickness(4, 3, 4, 3) };
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) };
    private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    public static void ShowOrFocus()
    {
        if (_open != null) { _open.Activate(); return; }
        _open = new RemoteSetupWindow();
        _open.Closed += (_, _) => _open = null;
        _open.Show();
    }

    private RemoteSetupWindow()
    {
        Title = "Remote+ setup"; SizeToContent = SizeToContent.WidthAndHeight; ResizeMode = ResizeMode.NoResize;
        Style = (Style)FindResource("DarkWindow"); WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Showstream.Theming.ThemeManager.TitleBar(this);
        TextBlock Label(string t) => new() { Text = t, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
        TextBlock Hint(string t) => new() { Text = t, Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, MaxWidth = 380 };
        var c = RemoteControl.Load();
        _server.Text = c.Server ?? "";
        bool hadKey = RemoteControl.HasKey;
        var save = new Button { Content = "Save and connect", Padding = new Thickness(14, 5, 14, 5), IsDefault = true };
        var close = new Button { Content = "Close", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        save.Click += async (_, _) => await Save();
        _helper.Click += async (_, _) => await ToggleHelper();
        close.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                new TextBlock { Text = "Remote+", FontSize = 22, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Bahnschrift") },
                Hint("Lets your team see and control this PC from a web browser. It connects to your own Remote+ server; the key is the agent token the server printed when it was installed."),
                Label("Server address"), _server,
                Label("Key"), _key,
                Hint(hadKey ? "A key is saved. Leave this empty to keep it." : "Paste the key here."),
                // shortcut: hidden until the helper is tested on a real PC; show this panel to ship it
                new StackPanel { Visibility = Visibility.Collapsed, Children = {
                    Label("Admin prompts"),
                    Hint("Windows shows admin prompts, the lock screen and the login screen where normal apps can't see them. Turn this on so your team can see and answer them too (asks for admin once)."),
                    _helper } },
                _state,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { save, close } },
            },
        };
        _timer.Tick += async (_, _) => await ShowState();
        Loaded += async (_, _) => { _timer.Start(); await ShowState(); };
        Closed += (_, _) => _timer.Stop();
    }

    private readonly Button _helper = new() { Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };

    private async Task ToggleHelper()
    {
        bool on = RemoteControl.Helper && !RemoteControl.HelperStale;
        if (!on && (string.IsNullOrWhiteSpace(RemoteControl.Load().Server) || !RemoteControl.HasKey)) { _state.Text = "Save the server address and key first."; return; }
        _helper.IsEnabled = false;
        _state.Text = "Click Yes on the admin prompt…";
        bool ok = await RemoteControl.InstallHelper(remove: on);
        _helper.IsEnabled = true;
        _state.Text = ok ? (on ? "Admin prompts: off. Production+ runs Remote+ itself again." : "Admin prompts: on. Connecting…") : "Not changed (the admin prompt was declined, or it failed).";
    }

    private async Task Save()
    {
        var s = _server.Text.Trim().TrimEnd('/');
        if (!s.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http") || u.Host.Length == 0) { _state.Text = "That server address doesn't look right. Example: https://remote.yourcompany.com"; return; }
        if (_key.Password.Trim().Length == 0 && !RemoteControl.HasKey) { _state.Text = "Paste the key first."; return; }
        try { RemoteControl.Setup(s, _key.Password); } catch (Exception ex) { App.LogError(ex); _state.Text = "Couldn't save: " + ex.Message; return; }
        _server.Text = s; _key.Clear();
        _state.Text = "Saved. Connecting…";
        if (RemoteControl.Helper && !await RemoteControl.InstallHelper(remove: false))   // the helper keeps its own copy of the address and key
            _state.Text = "Saved, but the admin-prompt helper still uses the old address and key (the admin prompt was declined).";
    }

    private async Task ShowState()
    {
        var c = RemoteControl.Load();
        _helper.Content = !RemoteControl.Helper ? "Turn on" : RemoteControl.HelperStale ? "Update (newer Remote+ installed)" : "Turn off";
        if (!_helper.IsEnabled) return;   // waiting for the admin prompt
        using var d = await RemoteControl.Status();
        bool connected = d != null && d.RootElement.TryGetProperty("connected", out var x) && x.ValueKind == JsonValueKind.True;
        if (c.Off) _state.Text = "Remote+ is switched off on this PC (Shift + right-click the tray icon to turn it back on).";
        else if (string.IsNullOrWhiteSpace(c.Server) || !RemoteControl.HasKey) _state.Text = "Not set up yet.";
        else if (connected) _state.Text = "● Connected to " + c.Server + ". This PC shows up there now.";
        else if (_state.Text != "Saved. Connecting…" || d != null) _state.Text = d == null ? "Starting Remote+…" : "Not connected. Check the address and key, and that this PC is online (see remoteplus.log in the Production+ data folder).";
    }
}

/// <summary>A red bar across the top of the main screen while someone controls this PC. Main screen only: the output monitor stays clean.
/// Click-through, and never takes focus.</summary>
public sealed class ControlBanner : Window
{
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int i, int v);

    private static ControlBanner? _shown;
    private readonly Border _bar = new();
    private readonly TextBlock _text = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI"), Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

    private ControlBanner(bool local)
    {
        Title = "Remote+ control banner";
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        ShowActivated = false; ShowInTaskbar = false; Topmost = true; Focusable = false; IsHitTestVisible = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = local ? -20000 : 0; Top = 0; Width = SystemParameters.PrimaryScreenWidth; Height = 44;
        _bar.Child = _text; Content = _bar;
        SourceInitialized += (_, _) => { var h = new WindowInteropHelper(this).Handle; SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x20 | 0x80); };   // NOACTIVATE | TRANSPARENT | TOOLWINDOW
    }

    private static readonly Brush Red = new SolidColorBrush(Color.FromArgb(235, 214, 40, 40)), Amber = new SolidColorBrush(Color.FromArgb(235, 196, 120, 0));

    public static void Set((string Who, bool Control)? who, bool local)
    {
        if (who is not { } w) { _shown?.Close(); _shown = null; return; }
        if (_shown == null) { _shown = new ControlBanner(local); _shown.Show(); }
        var name = w.Who == "" ? "someone" : w.Who;
        bool many = w.Who.Contains(" and ");
        _shown._text.Text = w.Control ? $"●  Remote+: {name} {(many ? "are" : "is")} controlling this PC" : $"●  Remote+: {name} {(many ? "are" : "is")} watching this PC";
        _shown._bar.Background = w.Control ? Red : Amber;
        _shown.Topmost = false; _shown.Topmost = true;   // stay above a window that went topmost after us
    }
}
