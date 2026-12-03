using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PptNdi.Ppt;

/// <param name="Dir">Subfolder below the show folder, "/"-separated, "" at the top.</param>
public sealed record DeckFile(string Id, string Name, string Dir, DateTime Modified);

/// <summary>Result of an open/close. Ask = "show" (a slide show is running) or "unsaved" (File has unsaved changes): repeat with that confirmation.</summary>
public sealed record DeckResult(bool Ok, string Message, string? Ask = null, string? File = null);

/// <summary>
/// Show folder and optional key for opening/closing decks remotely. Kept in its own file (decks.json), NOT in Settings:
/// the web remote can read and write every Settings property, and must never reach the folder or the key.
/// </summary>
public sealed class DeckConfig
{
    public string Folder { get; set; } = "";
    public string KeySalt { get; set; } = "";
    public string KeyHash { get; set; } = "";      // PBKDF2; the key itself is never stored

    private static readonly object Gate = new();
    private static DeckConfig? _current;
    private static string FilePath => Path.Combine(Settings.Dir, "decks.json");

    public static DeckConfig Current
    {
        get
        {
            lock (Gate)
            {
                if (_current != null) return _current;
                if (!File.Exists(FilePath)) return _current = new();
                // an unreadable file must not silently drop the key: lock until a new key (or none) is set on this PC
                try { return _current = JsonSerializer.Deserialize<DeckConfig>(File.ReadAllText(FilePath)) ?? new(); }
                catch (Exception ex) { Log.Write("DeckConfig", ex); return _current = new() { KeyHash = "unreadable" }; }
            }
        }
    }

    public bool NeedsKey => KeyHash.Length > 0;

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public void SetKey(string key)
    {
        if (key.Length == 0) { KeySalt = KeyHash = ""; return; }
        var salt = RandomNumberGenerator.GetBytes(16);
        KeySalt = Convert.ToBase64String(salt);
        KeyHash = Convert.ToBase64String(Derive(key, salt));
    }

    public bool KeyOk(string? key)
    {
        if (!NeedsKey) return true;
        if (string.IsNullOrEmpty(key)) return false;
        try { return CryptographicOperations.FixedTimeEquals(Derive(key, Convert.FromBase64String(KeySalt)), Convert.FromBase64String(KeyHash)); }
        catch { return false; }
    }

    private static byte[] Derive(string key, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(key, salt, 100_000, HashAlgorithmName.SHA256, 32);

    /// <summary>Decks in the show folder and its subfolders, sorted folder by folder. Opened by id, so no path ever comes from the network.</summary>
    public List<DeckFile> Files()
    {
        var list = new List<DeckFile>();
        if (Folder.Length == 0 || !Directory.Exists(Folder)) return list;
        var opt = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 8, IgnoreInaccessible = true };   // depth cap also stops link loops
        foreach (var f in new DirectoryInfo(Folder).EnumerateFiles("*", opt))
            if (f.Extension.ToLowerInvariant() is ".pptx" or ".ppsx" or ".ppt" && !f.Name.StartsWith("~$"))
            {
                var rel = Path.GetRelativePath(Folder, f.FullName);
                list.Add(new DeckFile(IdOf(rel), f.Name, (Path.GetDirectoryName(rel) ?? "").Replace('\\', '/'), f.LastWriteTime));
            }
        var c = StringComparer.CurrentCultureIgnoreCase;
        return list.OrderBy(f => f.Dir.Split('/'), Comparer<string[]>.Create((a, b) =>
        {
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++) { int r = c.Compare(a[i], b[i]); if (r != 0) return r; }
            return a.Length - b.Length;
        })).ThenBy(f => f.Name, c).ToList();
    }

    // relative path; for top-level files that is the file name, so their ids are the same as before
    private static string IdOf(string rel) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rel.ToLowerInvariant())))[..16];

    public string? PathOf(string id)
    {
        var f = Files().FirstOrDefault(x => x.Id == id);
        return f == null ? null : Path.Combine(Folder, f.Dir, f.Name);
    }
}

public sealed partial class PptMonitor
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _jobs = new();
    private static readonly HashSet<string> _openedHere = new(StringComparer.OrdinalIgnoreCase);   // opened read-only by PPT+: nothing to save

    private void RunJobs() { while (_run && _jobs.TryDequeue(out var j)) j(); }

    /// <summary>Runs on the monitor thread, which owns all PowerPoint calls.</summary>
    private async Task<DeckResult> OnMonitor(Func<DeckResult> work)
    {
        var tcs = new TaskCompletionSource<DeckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool abandoned = false, started = false; var gate = new object();
        _jobs.Enqueue(() =>
        {
            lock (gate) { if (abandoned) return; started = true; }     // never act long after the person was told it failed
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { Log.Write("Deck", ex); tcs.TrySetResult(new(false, "PowerPoint refused: " + ex.GetBaseException().Message)); }
        });
        _wake.Set();
        if (await Task.WhenAny(tcs.Task, Task.Delay(45000)) == tcs.Task) return await tcs.Task;
        lock (gate) { if (!started) abandoned = true; }
        return new(false, started ? "PowerPoint is taking a long time. Check for a message box on that PC." : "PowerPoint is busy, nothing was changed.");
    }

    public Task<DeckResult> CloseDecks(bool confirmShow, bool discard) => OnMonitor(() =>
    {
        var appObj = GetActive("PowerPoint.Application");
        if (appObj == null) return new(true, "PowerPoint isn't running");
        try { return CloseAll(appObj, confirmShow, discard) ?? new(true, "Closed"); }
        finally { Marshal.ReleaseComObject(appObj); }
    });

    public Task<DeckResult> OpenDeck(string path, bool confirmShow, bool discard) => OnMonitor(() =>
    {
        if (!File.Exists(path)) return new(false, "That file is no longer in the show folder");
        // make sure it can be read (e.g. Dropbox online-only) before the current deck is closed
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) _ = fs.ReadByte();

        var appObj = GetActive("PowerPoint.Application");
        if (appObj == null)
        {
            var type = Type.GetTypeFromProgID("PowerPoint.Application");
            if (type == null) return new(false, "PowerPoint isn't installed on this PC");
            appObj = Activator.CreateInstance(type)!;
        }
        try
        {
            dynamic app = appObj;
            app.Visible = -1;
            var stop = CloseAll(appObj, confirmShow, discard);
            if (stop != null) return stop;
            int security = (int)app.AutomationSecurity;
            dynamic pres;
            try
            {
                app.AutomationSecurity = 3;                          // force-disable macros in remotely opened files
                pres = app.Presentations.Open(path, -1, 0, -1);      // read-only, keep its name, with a window
            }
            finally { app.AutomationSecurity = security; }
            _openedHere.Add((string)pres.FullName);
            pres.SlideShowSettings.RangeType = 1;                    // ppShowAll: from slide 1
            pres.SlideShowSettings.Run();
            return new(true, "Presenting " + Path.GetFileName(path));
        }
        finally { Marshal.ReleaseComObject(appObj); }
    });

    /// <summary>Closes every deck; closing a deck ends its show, so there is no separate exit (that redrew the editing view first). Returns null when done, or what to ask first (then nothing has been touched).</summary>
    private DeckResult? CloseAll(object appObj, bool confirmShow, bool discard)
    {
        dynamic app = appObj;
        if (!confirmShow && (int)app.SlideShowWindows.Count > 0)
            return new(false, "A slide show is running", "show", (string)app.SlideShowWindows.Item(1).Presentation.Name);
        int n = (int)app.Presentations.Count;
        if (!discard)
            for (int i = 1; i <= n; i++)
            {
                dynamic p = app.Presentations.Item(i);
                if ((int)p.Saved == 0 && !_openedHere.Contains((string)p.FullName))
                    return new(false, "Unsaved changes", "unsaved", (string)p.Name);
            }
        for (int i = (int)app.Presentations.Count; i >= 1; i--)
        {
            dynamic p = app.Presentations.Item(i);
            string full = (string)p.FullName;
            p.Saved = -1;      // checked above; stops PowerPoint's own "save?" box from blocking
            p.Close();
            _openedHere.Remove(full);
        }
        return null;
    }
}
