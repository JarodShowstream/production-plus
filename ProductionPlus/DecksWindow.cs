using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ProductionPlus;

/// <summary>Open, present and close the PowerPoint files of one PC, through PPT+'s own deck API on that PC.</summary>
public sealed class DecksWindow : Window
{
    private sealed record Deck(string Id, string Name, string? Dir, DateTime Modified);     // Dir: subfolder, null from PPT+ before 1.1.2
    private sealed record DeckList(bool FolderSet, bool NeedKey, List<Deck> Files);
    private sealed record Reply(bool Ok, string Message, string? Ask, string? File);

    private static readonly Dictionary<string, string> Keys = new();       // per PC, until Sentry+ closes; never written to disk
    private readonly KnownPc _pc; private readonly AppState _app;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly StackPanel _list = new();
    private readonly TextBlock _msg = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly PasswordBox _key = new() { Width = 170, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _keyRow = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed };
    private readonly Button _close = new() { Content = "Close the current deck", Padding = new Thickness(12, 6, 12, 6) };
    private readonly Button _refresh = new() { Content = "Refresh", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
    private string Api => $"http://{_pc.Ip}:{_app.RemotePort}/api/";

    public DecksWindow(Window owner, KnownPc pc, AppState app)
    {
        _pc = pc; _app = app;
        Owner = owner; Title = "Decks on " + pc.Machine; Width = 560; Height = 600; MinWidth = 420; MinHeight = 320;
        Style = (Style)FindResource("DarkWindow"); WindowStartupLocation = WindowStartupLocation.CenterOwner; Icon = owner.Icon;
        Showstream.Theming.ThemeManager.TitleBar(this);
        var root = new DockPanel { Margin = new Thickness(22, 18, 22, 18) };
        var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top);
        top.Children.Add(new TextBlock { Text = "Decks on " + pc.Machine, FontSize = 20, FontWeight = FontWeights.Bold });
        top.Children.Add(new TextBlock { Text = "Presenting a deck closes the one that is open now. Files open read-only.", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 2, 0, 12) });
        _keyRow.Children.Add(new TextBlock { Text = "Key for this PC", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }); _keyRow.Children.Add(_key);
        if (Keys.TryGetValue(pc.Machine, out var k)) _key.Password = k;
        top.Children.Add(_keyRow);
        root.Children.Add(top);
        var foot = new DockPanel { Margin = new Thickness(0, 12, 0, 0) }; DockPanel.SetDock(foot, Dock.Bottom);
        DockPanel.SetDock(_refresh, Dock.Right); DockPanel.SetDock(_close, Dock.Right);
        foot.Children.Add(_refresh); foot.Children.Add(_close); foot.Children.Add(_msg);
        root.Children.Add(foot);
        root.Children.Add(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        _close.Click += async (_, _) => await Do("Closing…", "ppt/close?");
        _refresh.Click += async (_, _) => await Run(LoadList);
        Loaded += async (_, _) => await Run(async () => { if (!_app.Running) await LaunchPpt(); await LoadList(); });
    }

    private async Task Run(Func<Task> work)
    {
        IsEnabled = false;
        try { await work(); }
        catch (Exception ex) { _msg.Text = "Can't reach PPT+ on " + _pc.Machine + ": " + ex.GetBaseException().Message; }
        IsEnabled = true;
    }

    private async Task LaunchPpt()
    {
        _msg.Text = "Starting PPT+…";
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{_pc.Ip}:{Agent.Port}/api/agent/launch?app=ppt");
        req.Headers.Add("X-ProdPlus", "1");
        using (var r = await _http.SendAsync(req)) r.EnsureSuccessStatusCode();
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(1000);
            try { using var t = new CancellationTokenSource(1500); await _http.GetStringAsync(Api + "state", t.Token); return; } catch { }
        }
    }

    private async Task LoadList()
    {
        var l = JsonSerializer.Deserialize<DeckList>(await _http.GetStringAsync(Api + "ppt/files"), Agent.Json)!;
        _keyRow.Visibility = l.NeedKey ? Visibility.Visible : Visibility.Collapsed;
        _list.Children.Clear();
        _msg.Text = "";
        if (l.Files.Count == 0)
            _list.Children.Add(new TextBlock { Style = (Style)FindResource("Hint"), Text = l.FolderSet ? "No PowerPoint files in the show folder." : $"No show folder set on {_pc.Machine}. Choose it in PPT+ on that PC." });
        string[] last = [];
        foreach (var f in l.Files)
        {
            // a heading for each folder level that differs from the previous deck's folder
            var parts = string.IsNullOrEmpty(f.Dir) ? [] : f.Dir.Split('/');
            int i = 0; while (i < parts.Length && i < last.Length && parts[i] == last[i]) i++;
            for (; i < parts.Length; i++)
                _list.Children.Add(new TextBlock { Text = "▸ " + parts[i], FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Dim"), Margin = new Thickness(i * 18, 8, 8, 2), TextTrimming = TextTrimming.CharacterEllipsis });
            last = parts;
            var row = new DockPanel { Margin = new Thickness(parts.Length * 18, 5, 8, 5) };
            var b = new Button { Content = "Present", Padding = new Thickness(12, 4, 12, 4), VerticalAlignment = VerticalAlignment.Center };
            b.Click += async (_, _) => await Do("Opening " + f.Name + "…", "ppt/open?file=" + Uri.EscapeDataString(f.Id));
            DockPanel.SetDock(b, Dock.Right); row.Children.Add(b);
            var t = new StackPanel();
            t.Children.Add(new TextBlock { Text = f.Name, ToolTip = f.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            t.Children.Add(new TextBlock { Text = "changed " + f.Modified.ToString("d MMM yyyy HH:mm"), FontSize = 11.5, Foreground = (Brush)FindResource("Dim") });
            row.Children.Add(t); _list.Children.Add(row);
        }
    }

    private Task Do(string busy, string path) => Run(async () =>
    {
        string extra = "";
        while (true)
        {
            _msg.Text = busy;
            using var req = new HttpRequestMessage(HttpMethod.Post, Api + path + extra);
            req.Headers.Add("X-ProdPlus", "1");
            if (_key.Password.Length > 0) req.Headers.Add("X-Deck-Key", Uri.EscapeDataString(_key.Password));
            using var res = await _http.SendAsync(req);
            var r = JsonSerializer.Deserialize<Reply>(await res.Content.ReadAsStringAsync(), Agent.Json)!;
            if (r.Ask != "key") Keys[_pc.Machine] = _key.Password;
            else { _keyRow.Visibility = Visibility.Visible; _key.Focus(); }
            if (r.Ask == "show" && Sure($"{r.File} is presenting now on {_pc.Machine}. End the show?")) { extra += "&show=1"; continue; }
            if (r.Ask == "unsaved" && Sure($"{r.File} on {_pc.Machine} has unsaved changes. Close without saving?")) { extra += "&discard=1"; continue; }
            _msg.Text = r.Ask is "show" or "unsaved" ? "Cancelled, nothing changed" : r.Message;
            return;
        }
    });

    private bool Sure(string q) => MessageBox.Show(this, q, "Sentry+", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
}
