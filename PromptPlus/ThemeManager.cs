using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Showstream.Theming;

/// <summary>
/// Light or dark, following Windows (Settings → Personalisation → Colours → app mode), live.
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
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => TitleBar((Window)s)));
        Apply(ReadWindows());
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General) return;
            app.Dispatcher.BeginInvoke(() => { var light = ReadWindows(); if (light != IsLight) Apply(light); });
        };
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
        }
        catch { }
    }
}
