using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Showstream.Theming;

/// <summary>
/// Reading, backing up and moving settings.json files. Linked into every app of the suite (Shared/SettingsMenu.cs).
/// An app's settings travel as { "prodplus": "settings", "app": "TimerPlus", "version": "1.0.18", "settings": { … } }.
/// </summary>
public static class SettingsFile
{
    /// <summary>--settings / --settings-dir (tests): the file the app really uses.</summary>
    public static string? Override;
    public static string PathFor(string folder) => Override ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), folder, "settings.json");
    public static Version AppVersion => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);

    // sound devices and files exist on one PC only: never exported, and an import or a whole-machine import never changes them
    static readonly HashSet<string> Local = new() { "AudioDeviceId", "VoiceSource", "Device", "InputDevice", "OutEn", "OutFr", "OutSolo", "InputFile", "PackDir", "LastScriptPath", "RecentMeetings" };
    static readonly HashSet<string> Names = new() { "SlideName", "NextName", "NotesName", "PrompterName", "PresenterName", "DsmName", "TestName", "NdiName" };

    public static JsonObject Read(string file)
    {
        try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public static string Export(string folder, string file)
    {
        var s = Read(file);
        foreach (var k in Local) s.Remove(k);
        return new JsonObject { ["prodplus"] = "settings", ["app"] = folder, ["version"] = AppVersion.ToString(3), ["settings"] = s }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Opens an exported file. Throws a readable message when it isn't one, or is for another app.</summary>
    public static (JsonObject settings, Version version) Open(string json, string folder)
    {
        JsonObject? o; try { o = JsonNode.Parse(json) as JsonObject; } catch (JsonException) { o = null; }
        if (o?["prodplus"]?.ToString() != "settings" || o["settings"] is not JsonObject s) throw new InvalidDataException("That isn't a Production+ settings file.");
        if (o["app"]?.ToString() != folder) throw new InvalidDataException($"Those settings are for another app ({o["app"]}).");
        _ = Version.TryParse(o["version"]?.ToString(), out var v);
        return (s.DeepClone().AsObject(), v ?? new Version(0, 0));
    }

    /// <summary>The incoming settings with this PC's own values put back in.</summary>
    public static string Merge(JsonObject incoming, JsonObject mine, bool keepNames, bool keepPort)
    {
        void Keep(JsonObject to, JsonObject from, string key)
        {
            if (from[key] is { } v) to[key] = v.DeepClone(); else to.Remove(key);      // not set here: the app's default
        }
        foreach (var k in Local) Keep(incoming, mine, k);
        if (keepPort) Keep(incoming, mine, "RemotePort");
        if (keepNames)
        {
            foreach (var k in Names) Keep(incoming, mine, k);
            // Placeholder+ cameras by position, Timer+ clocks by kind
            if (incoming["Cams"] is JsonArray ci)
                for (int i = 0; i < ci.Count; i++) if (ci[i] is JsonObject c) c["Name"] = (mine["Cams"] as JsonArray)?.ElementAtOrDefault(i)?["Name"]?.DeepClone() ?? $"CAM {i + 1}";
            if (incoming["Clocks"] is JsonArray ki && mine["Clocks"] is JsonArray km)
                foreach (var c in ki.OfType<JsonObject>())
                    if (km.OfType<JsonObject>().FirstOrDefault(m => m["Kind"]?.ToString() == c["Kind"]?.ToString())?["NdiName"] is { } n) c["NdiName"] = n.DeepClone();
        }
        return incoming.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Replaces settings.json, keeping the old one beside it as settings.backup-date-time.json.</summary>
    public static void Replace(string file, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (File.Exists(file)) File.Copy(file, Path.Combine(Path.GetDirectoryName(file)!, $"settings.backup-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);
        File.WriteAllText(file, json);
    }

    /// <summary>First thing in OnStartup: after a reset or import the new copy waits here until the old one is gone.</summary>
    public static void WaitForOld(string[] args)
    {
        int i = Array.IndexOf(args, "--after");
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out int pid)) return;
        try { using var p = Process.GetProcessById(pid); p.WaitForExit(15000); } catch { }
    }

    /// <summary>Closes the app the normal way, and once it has really saved and quit, swaps the file and opens it again.</summary>
    public static void ReplaceAndRestart(Window main, string file, Func<string> json)
    {
        bool go = true;
        Application.Current.Exit += (_, _) =>
        {
            if (!go) return;
            try { Replace(file, json()); } catch (Exception ex) { MessageBox.Show("The settings couldn't be changed: " + ex.Message, main.Title, MessageBoxButton.OK, MessageBoxImage.Error); }
            var si = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
            var old = Environment.GetCommandLineArgs().Skip(1).ToList();
            int i = old.IndexOf("--after"); if (i >= 0) old.RemoveRange(i, Math.Min(2, old.Count - i));
            foreach (var a in old) si.ArgumentList.Add(a);
            si.ArgumentList.Add("--after"); si.ArgumentList.Add(Environment.ProcessId.ToString());
            Process.Start(si);
        };
        main.Close();
        // "Cancel" on a save question keeps the app open: then forget the whole thing
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        t.Tick += (_, _) => { t.Stop(); go = false; };
        t.Start();
    }
}

/// <summary>
/// Simple / Advanced: elements tagged th:Mode.Advanced="True" (or Mode.SetAdvanced in code) are hidden in Simple mode.
/// Saved per app in mode.txt beside its settings.json. A PC that already has settings starts in Advanced, a new one in Simple.
/// </summary>
public static class Mode
{
    public static readonly DependencyProperty AdvancedProperty = DependencyProperty.RegisterAttached("Advanced", typeof(bool), typeof(Mode),
        new PropertyMetadata(false, (d, e) => { if ((bool)e.NewValue && d is UIElement u) { if (Tagged.Count > 400) Tagged.RemoveAll(w => !w.TryGetTarget(out _)); Tagged.Add(new WeakReference<UIElement>(u)); Show(u); } }));
    public static void SetAdvanced(UIElement e, bool v) => e.SetValue(AdvancedProperty, v);
    public static bool GetAdvanced(UIElement e) => (bool)e.GetValue(AdvancedProperty);

    static readonly List<WeakReference<UIElement>> Tagged = new();
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, object> Was = new();   // visibility before Simple hid it
    static string? _file;
    public static bool Simple { get; private set; }
    public static event Action? Changed;

    /// <summary>Reads this app's mode once; later calls do nothing.</summary>
    public static void Load(string folder)
    {
        if (_file != null) return;
        var settings = SettingsFile.PathFor(folder);
        _file = Path.Combine(Path.GetDirectoryName(settings)!, "mode.txt");
        string? t = null; try { if (File.Exists(_file)) t = File.ReadAllText(_file).Trim(); } catch { }
        // no choice saved yet: a PC that already has this app's files is an existing install, and stays on Advanced
        Simple = t == null ? !(Directory.Exists(Path.GetDirectoryName(settings)) && Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(settings)!).Any()) : t == "simple";
        ApplyAll(); Changed?.Invoke();
        // again once the window has finished loading, in case a tab control picks its open tab after this
        Application.Current?.Dispatcher.BeginInvoke(ApplyAll, DispatcherPriority.Loaded);
    }

    public static void Set(bool simple)
    {
        if (simple == Simple) return;
        Simple = simple;
        try { if (_file != null) { Directory.CreateDirectory(Path.GetDirectoryName(_file)!); File.WriteAllText(_file, simple ? "simple" : "advanced"); } } catch { }
        ApplyAll(); Changed?.Invoke();
    }

    static void ApplyAll()
    {
        Tagged.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var w in Tagged.ToList()) if (w.TryGetTarget(out var u)) Show(u);
    }

    static void Show(UIElement u)
    {
        if (Simple)
        {
            if (!(u.Visibility == Visibility.Collapsed && Was.TryGetValue(u, out _))) { Was.AddOrUpdate(u, u.Visibility); u.Visibility = Visibility.Collapsed; }
            // a hidden tab that was open: open the first one still shown
            if (u is TabItem { IsSelected: true } ti && ItemsControl.ItemsControlFromItemContainer(ti) is TabControl tc)
                tc.SelectedItem = tc.Items.OfType<TabItem>().FirstOrDefault(i => i.Visibility == Visibility.Visible);
        }
        else if (Was.TryGetValue(u, out var v)) { u.Visibility = (Visibility)v; Was.Remove(u); }
    }
}

/// <summary>Header button that switches between Simple and Advanced.</summary>
public sealed class ModeToggle : Button
{
    public string Folder { get; set; } = "";
    readonly TextBlock _text = new() { FontSize = 12.5 };

    public ModeToggle()
    {
        SetResourceReference(StyleProperty, typeof(Button));
        Padding = new Thickness(11, 6, 11, 6); Margin = new Thickness(0, 0, 8, 0); Focusable = false;
        ToolTip = "Simple shows only what you need during a show. Advanced shows every setting.";
        Content = _text;
        Loaded += (_, _) => { Mode.Load(Folder); Update(); Mode.Changed += Update; };
        Unloaded += (_, _) => Mode.Changed -= Update;
        Click += (_, _) => Mode.Set(!Mode.Simple);
    }

    void Update() => _text.Text = Mode.Simple ? "Simple" : "Advanced";
}

/// <summary>Small header button with Export settings…, Import settings… and Reset to defaults….</summary>
public sealed class SettingsMenu : Button
{
    public string App { get; set; } = "";       // "Timer+"
    public string Folder { get; set; } = "";    // "TimerPlus", the folder under %APPDATA%

    public SettingsMenu()
    {
        SetResourceReference(StyleProperty, typeof(Button));
        Padding = new Thickness(11, 6, 11, 6); Margin = new Thickness(0, 0, 8, 0); Focusable = false; ToolTip = "Export, import or reset the settings";
        Content = new TextBlock { Text = "\uE713", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14 };
        var m = new ContextMenu();
        void Add(string text, Action act)
        {
            var i = new MenuItem { Header = text };
            i.Click += (_, _) => { try { act(); } catch (Exception ex) { MessageBox.Show(Window.GetWindow(this)!, ex.Message, App, MessageBoxButton.OK, MessageBoxImage.Warning); } };
            m.Items.Add(i);
        }
        Add("Export settings…", Export); Add("Import settings…", Import); m.Items.Add(new Separator()); Add("Reset to defaults…", Reset);
        Click += (_, _) => { m.PlacementTarget = this; m.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; m.IsOpen = true; };
    }

    string File_ => SettingsFile.PathFor(Folder);

    void Export()
    {
        if (!File.Exists(File_)) throw new InvalidOperationException("Nothing has been changed from the defaults yet, so there is nothing to export.");
        var d = new Microsoft.Win32.SaveFileDialog { FileName = $"{App} settings.json", Filter = "Settings (*.json)|*.json" };
        if (d.ShowDialog(Window.GetWindow(this)) == true) File.WriteAllText(d.FileName, SettingsFile.Export(Folder, File_));
    }

    void Import()
    {
        var w = Window.GetWindow(this)!;
        var d = new Microsoft.Win32.OpenFileDialog { Filter = "Settings (*.json)|*.json" };
        if (d.ShowDialog(w) != true) return;
        var (incoming, version) = SettingsFile.Open(File.ReadAllText(d.FileName), Folder);
        var names = new CheckBox { Content = "Keep this PC's NDI names", IsChecked = true, Margin = new Thickness(0, 0, 0, 8) };
        var port = new CheckBox { Content = "Keep this PC's remote port", IsChecked = true, Margin = new Thickness(0, 0, 0, 8) };
        var extra = new List<UIElement>();
        bool hasNames = Folder != "InterpretPlus";
        if (hasNames) extra.Add(names);
        if (incoming.ContainsKey("RemotePort")) extra.Add(port);
        string newer = version > SettingsFile.AppVersion ? $"This file comes from a newer version ({version}). Some of it may not work here.\n\n" : "";
        if (!Ask(w, App, newer + $"Replace all {App} settings with this file? Your current settings will be backed up. Sound devices and file locations stay as they are on this PC.\n\n{App} closes and opens again, so its output stops for a few seconds.", "Import", extra)) return;
        bool keepNames = names.IsChecked == true, keepPort = port.IsChecked == true;
        // runs once the app has saved and quit, so "this PC's values" are the latest ones
        SettingsFile.ReplaceAndRestart(w, File_, () => SettingsFile.Merge(incoming, SettingsFile.Read(File_), keepNames, keepPort));
    }

    void Reset()
    {
        var w = Window.GetWindow(this)!;
        if (Ask(w, App, $"Reset all {App} settings to defaults? Your current settings will be backed up.\n\n{App} closes and opens again, so its output stops for a few seconds.", "Reset", new()))
            SettingsFile.ReplaceAndRestart(w, File_, () => "{}");
    }

    /// <summary>A question with Cancel as the default button.</summary>
    public static bool Ask(Window owner, string title, string text, string go, List<UIElement> extra)
    {
        var d = new Window { Owner = owner, Title = title, Width = 480, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        d.SetResourceReference(FrameworkElement.StyleProperty, "DarkWindow");
        var sp = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };
        sp.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 16) });
        foreach (var e in extra) sp.Children.Add(e);
        var ok = new Button { Content = go, Padding = new Thickness(18, 7, 18, 7) }; var no = new Button { Content = "Cancel", Padding = new Thickness(18, 7, 18, 7), Margin = new Thickness(10, 0, 0, 0), IsDefault = true, IsCancel = true };
        ok.Click += (_, _) => d.DialogResult = true;
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        row.Children.Add(ok); row.Children.Add(no); sp.Children.Add(row);
        d.Content = sp; d.Loaded += (_, _) => no.Focus();
        return d.ShowDialog() == true;
    }
}
