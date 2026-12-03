using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using Showstream.Theming;

namespace ProductionPlus;

/// <summary>Export all / Import all: one .prodplus-config file (a zip with each app's exported settings) to move a whole setup to another PC.</summary>
public static class ConfigBackup
{
    private const string Filter = "Production+ setup (*.prodplus-config)|*.prodplus-config";
    private static string FileOf(AppInfo a) => SettingsFile.PathFor(a.SettingsFolder);

    public static void Export(Window owner)
    {
        var apps = Suite.Apps.Where(a => File.Exists(FileOf(a))).ToList();
        if (apps.Count == 0) { Say(owner, "No app has saved settings on this PC yet."); return; }
        var d = new Microsoft.Win32.SaveFileDialog { FileName = $"{Environment.MachineName} {DateTime.Now:yyyy-MM-dd}.prodplus-config", Filter = Filter };
        if (d.ShowDialog(owner) != true) return;
        Write(d.FileName, apps);
        Say(owner, "Saved the settings of " + string.Join(", ", apps.Select(a => a.Name)) + ".\n\nPPT+'s show folder and deck key are not included: they belong to this PC.");
    }

    public static void Write(string file, List<AppInfo> apps)
    {
        using var zip = new ZipArchive(File.Create(file), ZipArchiveMode.Create);
        foreach (var a in apps)
            using (var w = new StreamWriter(zip.CreateEntry(a.SettingsFolder + ".json").Open())) w.Write(SettingsFile.Export(a.SettingsFolder, FileOf(a)));
    }

    public static void Import(Window owner)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Filter = Filter };
        if (d.ShowDialog(owner) != true) return;
        var found = new List<(AppInfo app, System.Text.Json.Nodes.JsonObject settings, Version version)>();
        using (var zip = ZipFile.OpenRead(d.FileName))
            foreach (var a in Suite.Apps)
                if (zip.GetEntry(a.SettingsFolder + ".json") is { Length: < 5_000_000 } e)
                    using (var r = new StreamReader(e.Open())) { var (s, v) = SettingsFile.Open(r.ReadToEnd(), a.SettingsFolder); found.Add((a, s, v)); }
        if (found.Count == 0) { Say(owner, "That file has no Production+ settings in it."); return; }

        var ticks = found.Select(f => new CheckBox { Content = f.app.Name, IsChecked = true, Margin = new Thickness(0, 0, 0, 8) }).ToList();
        var names = new CheckBox { Content = "Keep this PC's NDI names", IsChecked = true, Margin = new Thickness(0, 12, 0, 8) };
        var port = new CheckBox { Content = "Keep this PC's remote ports", IsChecked = true, Margin = new Thickness(0, 0, 0, 8) };
        var newest = found.Max(f => f.version)!;
        string newer = newest > SettingsFile.AppVersion ? $"This file comes from a newer version ({newest}). Some of it may not work here.\n\n" : "";
        if (!SettingsMenu.Ask(owner, "Import all", newer + "Replace the settings of these apps on this PC? The current ones are backed up first. Sound devices and file locations stay as they are on this PC.", "Import", ticks.Cast<UIElement>().Append(names).Append(port).ToList())) return;

        var chosen = found.Where((_, i) => ticks[i].IsChecked == true).ToList();
        // a running app would write its own settings back when it closes
        var open = chosen.Where(f => { using var p = f.app.Running(); return p != null; }).Select(f => f.app.Name).ToList();
        if (open.Count > 0) { Say(owner, "Close " + string.Join(", ", open) + " first, then import again. Nothing was changed."); return; }
        foreach (var (a, s, _) in chosen) SettingsFile.Replace(FileOf(a), SettingsFile.Merge(s, SettingsFile.Read(FileOf(a)), names.IsChecked == true, port.IsChecked == true));
        if (chosen.Count > 0) Say(owner, "Imported " + string.Join(", ", chosen.Select(f => f.app.Name)) + ".");
    }

    private static void Say(Window owner, string text) => MessageBox.Show(owner, text, "Production+", MessageBoxButton.OK, MessageBoxImage.Information);
}
