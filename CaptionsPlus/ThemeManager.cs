using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Showstream.Theming;

/// <summary>
/// Light or dark: Auto follows Windows (Settings → Personalisation → Colours → app mode), or forced Light / Dark.
/// The choice is shared by every Showstream app (%APPDATA%\Showstream\theme.txt) and changes them all live.
/// The neutral palette brushes in Themes/Dark.xaml bind their colour to <see cref="Live"/>; a bound brush
/// can't be frozen, so changing Live repaints every control. Accent colours stay the same in both modes.
/// Areas that must stay dark (prompter picture, its bars) use Themes/AlwaysDark.xaml, which has fixed colours.
/// Copied into each app (same file); keep them the same.
/// </summary>
public static class ThemeManager
{
    static readonly Dictionary<string, (string Dark, string Light)> Colours = new()
    {
        ["Bg"] = ("#0E0E11", "#F3F3F6"), ["Card"] = ("#18181C", "#FFFFFF"), ["CardHi"] = ("#202026", "#FFFFFF"),
        ["Line"] = ("#2A2A31", "#DADAE1"), ["InputBg"] = ("#121215", "#FFFFFF"), ["Text"] = ("#F2F2F7", "#1C1C22"),
        ["Dim"] = ("#8E8E98", "#65656F"), ["Live"] = ("#30D158", "#1E9E45"), ["Warn"] = ("#FF9F0A", "#C77400"),
        ["Bad"] = ("#FF453A", "#D93025"), ["Idle"] = ("#55555E", "#B9B9C1"),
        ["Ctl"] = ("#26262C", "#ECECF0"), ["CtlHover"] = ("#32323A", "#E1E1E7"), ["CtlHi"] = ("#2C2C34", "#E4E4EA"),
        ["Selected"] = ("#1B3A5E", "#DCE7FA"), ["Track"] = ("#3A3A42", "#C8C8D0"), ["TrackDim"] = ("#34343C", "#D8D8DF"),
        ["LineHi"] = ("#44444C", "#B4B4BE"), ["Chip"] = ("#1E1E24", "#ECECF0"), ["Deep"] = ("#111114", "#FAFAFC"),
        ["SoftText"] = ("#C9B6FF", "#5B3FBF"), ["ErrBg"] = ("#2A1416", "#FDECEC"), ["ErrLine"] = ("#5A2228", "#F1B8B4"),
        ["ErrText"] = ("#FF8A80", "#B3261E"),
        // launcher header gradient stops
        ["HeaderBg0"] = ("#2A1426", "#FBE7F0"), ["HeaderBg1"] = ("#18142A", "#ECE8FB"), ["HeaderBg2"] = ("#0E0E11", "#F3F3F6"),
    };

    /// <summary>The live palette the theme file binds to: {Binding [Bg], Source={x:Static th:ThemeManager.Live}}.</summary>
    public static Palette Live { get; } = new();
    public static bool IsLight { get; private set; }
    /// <summary>auto | light | dark, shared by every Showstream app.</summary>
    public static string Mode { get; private set; } = "auto";
    static readonly string PrefFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Showstream", "theme.txt");
    static FileSystemWatcher? _watch;
    public static event Action? Changed;

    public sealed class Palette : INotifyPropertyChanged
    {
        readonly Dictionary<string, Color> _c = new();
        public event PropertyChangedEventHandler? PropertyChanged;
        internal Palette() { foreach (var (k, v) in Colours) _c[k] = Parse(v.Dark); }
        public Color this[string key] => _c.TryGetValue(key, out var c) ? c : Colors.Magenta;
        internal void Set(bool light)
        {
            foreach (var (k, v) in Colours) _c[k] = Parse(light ? v.Light : v.Dark);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        }
    }

    static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    /// <summary>Call first thing in App.OnStartup, before any window is created.</summary>
    public static void Init(Application app)
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => { TitleBar((Window)s); KeepOnScreen((Window)s); }));
        Mode = ReadMode();
        Apply(Wanted());
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General) return;
            app.Dispatcher.BeginInvoke(Refresh);
        };
        // another Showstream app changed the choice
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PrefFile)!);
            _watch = new FileSystemWatcher(Path.GetDirectoryName(PrefFile)!, "theme.txt") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler h = (_, _) => app.Dispatcher.BeginInvoke(() => { Mode = ReadMode(); Refresh(); });
            _watch.Changed += h; _watch.Created += h; _watch.EnableRaisingEvents = true;
        }
        catch { }
    }

    static void Refresh() { var light = Wanted(); if (light != IsLight) Apply(light); else Changed?.Invoke(); }
    static bool Wanted() => Mode == "light" || (Mode != "dark" && ReadWindows());

    static string ReadMode()
    {
        try { var m = File.ReadAllText(PrefFile).Trim().ToLowerInvariant(); return m is "light" or "dark" ? m : "auto"; }
        catch { return "auto"; }
    }

    /// <summary>Auto → Light → Dark → Auto; saved for every Showstream app.</summary>
    public static void Cycle()
    {
        Mode = Mode switch { "auto" => "light", "light" => "dark", _ => "auto" };
        try { Directory.CreateDirectory(Path.GetDirectoryName(PrefFile)!); File.WriteAllText(PrefFile, Mode); } catch { }
        Refresh();
    }

    static bool ReadWindows()
    {
        var force = Environment.GetEnvironmentVariable("SHOWSTREAM_THEME"); // testing: light | dark
        if (force == "light" || force == "dark") return force == "light";
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    static void Apply(bool light)
    {
        IsLight = light;
        Live.Set(light);
        foreach (Window w in Application.Current.Windows) TitleBar(w);
        Changed?.Invoke();
    }

    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, [In, Out] int[] info);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, [In, Out] int[] rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, int flags);

    /// <summary>A window taller or wider than its screen is shrunk to fit, so the title bar is never above the top edge.</summary>
    static void KeepOnScreen(Window w)
    {
        if (w.WindowStyle == WindowStyle.None || w.WindowState == WindowState.Maximized) return;   // full-screen outputs
        if (w.WindowState == WindowState.Minimized)
        {
            void Later(object? s, EventArgs e) { w.StateChanged -= Later; KeepOnScreen(w); }
            w.StateChanged += Later;
            return;
        }
        var h = new WindowInteropHelper(w).Handle;
        int[] m = new int[10], r = new int[4]; m[0] = 40;      // MONITORINFO: size, screen, work area, flags
        if (h == IntPtr.Zero || !GetMonitorInfo(MonitorFromWindow(h, 2), m) || !GetWindowRect(h, r)) return;
        double dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w).DpiScaleX;
        int sw = m[7] - m[5], sh = m[8] - m[6];
        if (Environment.GetEnvironmentVariable("SHOWSTREAM_SCREEN")?.Split('x') is [var tw, var th]) { sw = (int)(int.Parse(tw) * dpi); sh = (int)(int.Parse(th) * dpi); }   // checks: pretend the screen is this small
        w.MinWidth = Math.Min(w.MinWidth, sw / dpi); w.MinHeight = Math.Min(w.MinHeight, sh / dpi);
        int cw = Math.Min(r[2] - r[0], sw), ch = Math.Min(r[3] - r[1], sh);
        int x = Math.Clamp(r[0], m[5], m[5] + sw - cw), y = Math.Clamp(r[1], m[6], m[6] + sh - ch);
        if (x != r[0] || y != r[1] || cw != r[2] - r[0] || ch != r[3] - r[1]) SetWindowPos(h, IntPtr.Zero, x, y, cw, ch, 0x14);   // no z-order change, no activate
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Dark or light Windows title bar to match.</summary>
    public static void TitleBar(Window w)
    {
        try
        {
            var h = new WindowInteropHelper(w).Handle;
            if (h == IntPtr.Zero) return;
            int dark = IsLight ? 0 : 1;
            DwmSetWindowAttribute(h, 20, ref dark, sizeof(int));
            var c = Live["Bg"];
            int caption = c.B << 16 | c.G << 8 | c.R;       // same colour as the window (Windows 11; older versions ignore it)
            DwmSetWindowAttribute(h, 35, ref caption, sizeof(int));
        }
        catch { }
    }
}

/// <summary>Small header button: ◐ Auto (follows Windows), ☀ Light, ☾ Dark. Click to switch; every app follows.</summary>
public sealed class ThemeToggle : Button
{
    public ThemeToggle()
    {
        SetResourceReference(StyleProperty, typeof(Button)); // same look as the app's buttons
        Padding = new Thickness(12, 6, 12, 6); MinWidth = 84; Focusable = false;
        Click += (_, _) => ThemeManager.Cycle();
        Loaded += (_, _) => { Show(); ThemeManager.Changed += Show; };
        Unloaded += (_, _) => ThemeManager.Changed -= Show;
    }
    void Show()
    {
        var (glyph, text) = ThemeManager.Mode switch { "light" => ("\uE706", "Light"), "dark" => ("\uE708", "Dark"), _ => ("\uE771", "Auto") };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        Content = sp;
        ToolTip = ThemeManager.Mode == "auto" ? "Theme follows Windows (now " + (ThemeManager.IsLight ? "light" : "dark") + "). Click for Light, then Dark."
                                              : $"Theme: {ThemeManager.Mode}. Click to switch. Applies to every Showstream app.";
    }
}
