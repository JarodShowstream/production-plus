using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ProductionPlus;

/// <summary>
/// Tabs: "All apps", then one per open app (and Sentry+). A docked app keeps running as its own program; Production+ only moves its
/// window over the tab area and keeps it there (moved, resized, minimised and brought forward with Production+). Nothing is embedded,
/// so a busy or crashed app can't freeze Production+ or the other apps. Undock leaves the window free where it was before.
/// </summary>
public partial class MainWindow
{
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string title);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    private const uint NOSIZE = 1, NOMOVE = 2, NOZORDER = 4, NOACTIVATE = 0x10, SHOWWINDOW = 0x40;
    private const int SW_SHOWNOACTIVATE = 4, SW_SHOWMINNOACTIVE = 7;

    // Docked apps hide their own taskbar buttons so only Production+ shows; Release puts them back
    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList { void HrInit(); void AddTab(IntPtr h); void DeleteTab(IntPtr h); void ActivateTab(IntPtr h); void SetActiveAlt(IntPtr h); }
    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")] private class TaskbarListClass { }
    private ITaskbarList? _taskbar;
    private void TaskbarButton(IntPtr h, bool show)
    {
        try
        {
            if (_taskbar == null) { _taskbar = (ITaskbarList)new TaskbarListClass(); _taskbar.HrInit(); }
            if (show) _taskbar.AddTab(h); else _taskbar.DeleteTab(h);
        }
        catch { } // no taskbar (Explorer restarting): the button just stays as it is
    }

    private sealed class Tab
    {
        public required string Id, Name; public required Brush Accent;
        public IntPtr Hwnd; public RECT? Before; public RECT Placed;
        public required Border Look; public required Button Dock;
    }
    private readonly Dictionary<string, Tab> _tabs = new();
    private Border? _homeTab, _otherTab;   // the two fixed tabs: All apps, Other software ("home", "other")
    private string _sel = "home", _pending = "";
    private HashSet<string> _undocked = LoadUndocked();
    // only windows the user has opened in a tab this session are ever moved: opening Production+ on a show PC rearranges nothing
    private readonly HashSet<string> _claimed = new();
    private bool _tabsHooked;

    private static string WorkspacePath => System.IO.Path.Combine(Suite.DataDir, "workspace.json");
    private static HashSet<string> LoadUndocked() { try { return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(WorkspacePath)) ?? new(); } catch { return new(); } }
    private void SaveUndocked() { try { File.WriteAllText(WorkspacePath, JsonSerializer.Serialize(_undocked)); } catch { } }
    private IntPtr Me => new WindowInteropHelper(this).Handle;
    private bool Docked(Tab t) => !_undocked.Contains(t.Id);
    private bool Held(Tab t) => Docked(t) && _claimed.Contains(t.Id);

    /// <summary>Called every second from Refresh: tabs follow the apps that are open.</summary>
    private void UpdateTabs()
    {
        bool first = !_tabsHooked;
        if (first) HookTabs();
        var open = new List<(string id, string name, string accent, IntPtr h)>();
        // Cables+ runs as admin, and Windows won't let Production+ move an admin app's window
        foreach (var a in Suite.Apps.Where(a => a.Id != "cables"))
        {
            using var p = a.Running();
            if (p != null && p.MainWindowHandle != IntPtr.Zero) open.Add((a.Id, a.Name, a.Accent, p.MainWindowHandle));
        }
        var sentry = FindWindow(null, "Sentry+");
        if (sentry != IntPtr.Zero) open.Add(("sentry", "Sentry+", "#FFC400", sentry));

        bool changed = first;   // the fixed tabs show from the start
        foreach (var gone in _tabs.Keys.Where(k => open.All(o => o.id != k)).ToList()) { _tabs.Remove(gone); _claimed.Remove(gone); changed = true; if (_sel == gone) _sel = "home"; }
        foreach (var (id, name, accent, h) in open)
        {
            if (!_tabs.TryGetValue(id, out var t)) { _tabs[id] = t = NewTab(id, name, accent); changed = true; }
            // keep the window first seen: MainWindowHandle can point at another of the app's windows (e.g. a fullscreen output) later
            if (t.Hwnd != h && !IsWindow(t.Hwnd)) { t.Hwnd = h; t.Before = null; t.Placed = default; }
        }
        if (_pending.Length > 0 && _tabs.ContainsKey(_pending)) { var id = _pending; _pending = ""; Select(id); }
        if (changed) DrawTabs();
        else Place(raise: false);
    }

    private void HookTabs()
    {
        _tabsHooked = true;
        LocationChanged += (_, _) => Place(raise: false);
        SizeChanged += (_, _) => Place(raise: false);
        Activated += (_, _) => Place(raise: true);
        StateChanged += (_, _) =>
        {
            foreach (var t in _tabs.Values.Where(t => Held(t) && IsWindow(t.Hwnd)))
                ShowWindow(t.Hwnd, WindowState == WindowState.Minimized ? SW_SHOWMINNOACTIVE : SW_SHOWNOACTIVATE);
            Place(raise: WindowState != WindowState.Minimized);
        };
        // closing Production+ gives every docked window back its own place
        Closing += (_, _) => { foreach (var t in _tabs.Values.Where(Held)) Release(t); };
    }

    private Tab NewTab(string id, string name, string accent)
    {
        var acc = Hex(accent);
        var dock = new Button { FontSize = 12, Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(10, 0, 0, 0), Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center };
        var look = new Border { CornerRadius = new CornerRadius(8, 8, 0, 0), Padding = new Thickness(14, 7, 8, 7), Margin = new Thickness(0, 0, 4, 0), BorderThickness = new Thickness(0, 0, 0, 3), Cursor = System.Windows.Input.Cursors.Hand,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { new Ellipse { Width = 10, Height = 10, Fill = acc, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = name, FontFamily = new FontFamily("Bahnschrift"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center }, dock } } };
        var t = new Tab { Id = id, Name = name, Accent = acc, Look = look, Dock = dock };
        look.MouseLeftButtonUp += (_, e) => { if (e.OriginalSource is DependencyObject d && IsInside(d, dock)) return; Select(id); };
        dock.Click += (_, _) => DockIt(t);
        // undocking is on right-click only, so a stray click on the tab can't pop the app out
        var undock = new MenuItem { Header = $"Undock {name} into its own window" };
        undock.Click += (_, _) => Undock(t);
        look.ContextMenu = new ContextMenu { Items = { undock } };
        look.ContextMenuOpening += (_, e) => { if (!Docked(t)) e.Handled = true; };
        return t;
    }

    private static bool IsInside(DependencyObject d, DependencyObject parent) { for (var x = d; x != null; x = VisualTreeHelper.GetParent(x)) if (x == parent) return true; return false; }

    private void DrawTabs()
    {
        Tabs.Children.Clear();
        Tabs.Visibility = Visibility.Visible;
        Border Fixed(string id, string text)
        {
            var b = new Border { CornerRadius = new CornerRadius(8, 8, 0, 0), Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 4, 0), BorderThickness = new Thickness(0, 0, 0, 3), Cursor = System.Windows.Input.Cursors.Hand,
                Child = new TextBlock { Text = text, FontFamily = new FontFamily("Bahnschrift"), FontSize = 16 } };
            b.MouseLeftButtonUp += (_, _) => Select(id);
            Tabs.Children.Add(b);
            return b;
        }
        _homeTab = Fixed("home", "All apps");
        _otherTab = Fixed("other", "Other software");
        foreach (var a in Suite.Apps.Select(a => a.Id).Append("sentry")) if (_tabs.TryGetValue(a, out var t)) Tabs.Children.Add(t.Look);
        Highlight();
    }

    private void Highlight()
    {
        foreach (var (b, id) in new[] { (_homeTab, "home"), (_otherTab, "other") })
            if (b != null) { b.Background = (Brush)FindResource(_sel == id ? "Card" : "Deep"); b.BorderBrush = _sel == id ? (Brush)FindResource("Text") : Brushes.Transparent; }
        foreach (var t in _tabs.Values)
        {
            t.Look.Background = (Brush)FindResource(_sel == t.Id ? "Card" : "Deep");
            t.Look.BorderBrush = _sel == t.Id ? t.Accent : Brushes.Transparent;
            t.Dock.Content = "⇲";
            t.Dock.Visibility = Docked(t) ? Visibility.Collapsed : Visibility.Visible;
            t.Dock.ToolTip = $"Dock: show {t.Name} inside Production+";
            t.Look.ToolTip = Docked(t) ? $"Right-click to undock {t.Name} into its own window" : null;
        }
        bool app = _tabs.ContainsKey(_sel);
        Racks.Visibility = app ? Visibility.Collapsed : Visibility.Visible;
        Rack.Visibility = _sel == "other" ? Visibility.Collapsed : Visibility.Visible;
        AppsArea.Visibility = _sel == "other" ? Visibility.Visible : Visibility.Collapsed;
        Host.Visibility = app ? Visibility.Visible : Visibility.Collapsed;
        if (app) HostText.Text = Docked(_tabs[_sel]) ? $"{_tabs[_sel].Name} shows here." : $"{_tabs[_sel].Name} is undocked, in its own window.";
        HostBring.Content = app && !Docked(_tabs[_sel]) ? "Dock it here" : "Bring it back here";
    }

    /// <summary>Opens a tab. A docked app's window is put over the tab area and given the keyboard; an undocked one is just brought forward.</summary>
    internal void ShowTab(string id) => Select(id);

    private void Select(string id)
    {
        _sel = id == "other" || _tabs.ContainsKey(id) ? id : "home";
        if (_tabs.TryGetValue(_sel, out var c) && Docked(c)) _claimed.Add(c.Id);
        Highlight();
        UpdateLayout();
        Place(raise: true);
        if (_tabs.TryGetValue(_sel, out var t) && IsWindow(t.Hwnd))
        {
            if (IsIconic(t.Hwnd)) ShowWindow(t.Hwnd, 9);
            SetForegroundWindow(t.Hwnd);
        }
    }

    /// <summary>Lines every docked window up with the tab area. raise: the open tab's window goes in front (only on the user's action, never on the timer).</summary>
    private void Place(bool raise)
    {
        if (!_tabsHooked || WindowState == WindowState.Minimized || Me == IntPtr.Zero) return;
        RECT area;
        try
        {
            var tl = Host.PointToScreen(new Point(0, 0)); var br = Host.PointToScreen(new Point(ActualWidth > 0 ? Host.ActualWidth : 0, Host.ActualHeight));
            if (Host.ActualWidth < 50 && Racks.ActualWidth > 50) { tl = Racks.PointToScreen(new Point(0, 0)); br = Racks.PointToScreen(new Point(Racks.ActualWidth, Racks.ActualHeight)); }
            area = new RECT { L = (int)tl.X, T = (int)tl.Y, R = (int)br.X, B = (int)br.Y };
        }
        catch (InvalidOperationException) { return; }       // not on screen yet
        foreach (var t in _tabs.Values.Where(Held))
        {
            if (!IsWindow(t.Hwnd)) continue;
            if (t.Before == null) { if (IsZoomed(t.Hwnd) || IsIconic(t.Hwnd)) ShowWindow(t.Hwnd, SW_SHOWNOACTIVATE); GetWindowRect(t.Hwnd, out var b); t.Before = b; }
            bool open = t.Id == _sel;
            bool moved = t.Placed.L != area.L || t.Placed.T != area.T || t.Placed.R != area.R || t.Placed.B != area.B;
            if (open && raise) SetWindowPos(t.Hwnd, IntPtr.Zero, area.L, area.T, area.R - area.L, area.B - area.T, NOACTIVATE | SHOWWINDOW);
            else if (!open && raise) SetWindowPos(t.Hwnd, Me, area.L, area.T, area.R - area.L, area.B - area.T, NOACTIVATE);      // just behind Production+
            else if (moved) SetWindowPos(t.Hwnd, IntPtr.Zero, area.L, area.T, area.R - area.L, area.B - area.T, NOACTIVATE | NOZORDER);
            t.Placed = area;
            TaskbarButton(t.Hwnd, show: false); // every pass: Windows can add the button back when the app is activated
        }
    }

    private void Release(Tab t)
    {
        if (IsWindow(t.Hwnd)) TaskbarButton(t.Hwnd, show: true);
        if (t.Before is { } b && IsWindow(t.Hwnd)) SetWindowPos(t.Hwnd, IntPtr.Zero, b.L, b.T, b.R - b.L, b.B - b.T, NOACTIVATE | NOZORDER);
        t.Before = null; t.Placed = default;
    }

    private void Undock(Tab t) { if (_claimed.Remove(t.Id)) Release(t); _undocked.Add(t.Id); SaveUndocked(); Highlight(); if (_sel == t.Id && IsWindow(t.Hwnd)) SetForegroundWindow(t.Hwnd); }
    private void DockIt(Tab t) { _undocked.Remove(t.Id); SaveUndocked(); t.Placed = default; Select(t.Id); }

    private void HostBring_Click(object sender, RoutedEventArgs e)
    {
        if (!_tabs.TryGetValue(_sel, out var t)) return;
        if (Docked(t)) { t.Placed = default; Select(t.Id); } else DockIt(t);
    }

    /// <summary>Open / Show on a row: a docked app opens in its tab (once its window is up).</summary>
    private bool ShowInTab(AppInfo a)
    {
        if (_undocked.Contains(a.Id)) return false;
        if (_tabs.ContainsKey(a.Id)) { Select(a.Id); return true; }
        _pending = a.Id;
        return false;
    }
}
