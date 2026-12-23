using System.IO;
using System.IO.Compression;

namespace ProductionPlus;

/// <summary>
/// Apps for other software (Suite.Apps with Optional): not in the installer. The launcher downloads each one's zip from the
/// GitHub release that matches this Production+ version, checks it against GitHub's checksum, and unpacks it into Suite.AppsDir\id.
/// </summary>
public static class OptionalApps
{
    static string Dir(AppInfo a) => Path.Combine(Suite.AppsDir, a.Id);
    static string VersionFile(AppInfo a) => Path.Combine(Dir(a), "version.txt");
    public static string Zip(AppInfo a) => Path.GetFileNameWithoutExtension(a.Exe) + ".zip";

    /// <summary>Installed by an older Production+: Update brings it in step.</summary>
    public static bool Stale(AppInfo a)
    {
        if (!a.Optional || !File.Exists(a.Path)) return false;
        try { return File.ReadAllText(VersionFile(a)).Trim() != Updater.Current.ToString(3); } catch { return true; }
    }

    /// <summary>Download and unpack (the app must be closed). Replaces an older copy only once the new one is unpacked.</summary>
    public static async Task Install(AppInfo a, IProgress<double> progress)
    {
        string zip;
        // shortcut: PRODPLUS_APPS_SOURCE (a folder of zips) installs builds before a release has them; for testing only
        var local = Environment.GetEnvironmentVariable("PRODPLUS_APPS_SOURCE");
        if (!string.IsNullOrEmpty(local) && File.Exists(Path.Combine(local, Zip(a)))) zip = Path.Combine(local, Zip(a));
        else
        {
            var r = await Updater.ThisVersion(Zip(a)) ?? throw new InvalidOperationException($"{a.Name} isn't available for Production+ {Updater.Current.ToString(3)}. Update Production+ first.");
            zip = await Updater.Download(r, progress, name: Zip(a));
        }
        var dir = Dir(a); var tmp = dir + ".new";
        await Task.Run(() =>
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            ZipFile.ExtractToDirectory(zip, tmp);   // refuses entries that would land outside tmp
            if (!File.Exists(Path.Combine(tmp, a.Exe))) { Directory.Delete(tmp, true); throw new InvalidDataException($"The download doesn't contain {a.Exe}."); }
            File.WriteAllText(Path.Combine(tmp, "version.txt"), Updater.Current.ToString(3));
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(tmp, dir);
        });
        if (zip.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) try { File.Delete(zip); } catch { }
    }

    public static void Remove(AppInfo a) { if (Directory.Exists(Dir(a))) Directory.Delete(Dir(a), true); }
}
