using System.Runtime.InteropServices;

namespace PptNdi.Ppt;

public sealed record NotesRun(string Text, bool Bold, bool Italic, bool Underline, string? Color = null, bool Cue = false);
public sealed record NotesParagraph(int IndentLevel, string? Bullet, IReadOnlyList<NotesRun> Runs, bool Heading = false, bool Direction = false);

public sealed class NotesDoc
{
    public static readonly NotesDoc Empty = new(new List<NotesParagraph>(), "");
    public IReadOnlyList<NotesParagraph> Paragraphs { get; }
    public string PlainText { get; }
    public NotesDoc(IReadOnlyList<NotesParagraph> p, string plain) { Paragraphs = p; PlainText = plain; }
    public static string TextOf(NotesParagraph p) => string.Concat(p.Runs.Select(r => r.Text)).Replace('\v', '\n');
}

public sealed record PptSnapshot(bool Running, bool InShow, bool ShowEnded, IntPtr ShowHwnd,
    string Presentation, int SlideIndex, int SlideCount);

public sealed record NextSlideInfo(string? ImagePath, bool IsEnd, int SlideIndex);

/// <summary>Polls PowerPoint over COM (no add-in needed). Raises events on its own background thread.</summary>
public sealed partial class PptMonitor : IDisposable
{
    public event Action<PptSnapshot>? SnapshotChanged;
    public event Action<NextSlideInfo>? NextChanged;
    public event Action<NotesDoc, int, int, bool>? NotesChanged; // doc, slide, count, slideChanged

    public string? LastError { get; private set; }
    public PptSnapshot Snapshot { get; private set; } = new(false, false, false, IntPtr.Zero, "", 0, 0);

    private readonly Func<(int w, int h)> _exportSize;
    private readonly Thread _thread;
    private volatile bool _run = true;
    private string _lastKey = "";
    private string _lastNotesText = "\0";
    private DateTime _lastNotesCheck;
    private readonly Dictionary<string, string> _exportCache = new();
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PptNdi");
    private int _gcCounter;
    private readonly AutoResetEvent _wake = new(false);

    public PptMonitor(Func<(int w, int h)> exportSize)
    {
        _exportSize = exportSize;
        Directory.CreateDirectory(_tempDir);
        foreach (var f in Directory.GetFiles(_tempDir, "*.png")) TryDelete(f);
        _thread = new Thread(Loop) { IsBackground = true, Name = "PPT monitor" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private int _pendingSlideMove;

    /// <summary>Advance (+1) or go back (-1) a slide/build. Runs on the monitor thread.</summary>
    public void RequestSlideMove(int dir) { Interlocked.Add(ref _pendingSlideMove, Math.Sign(dir)); _wake.Set(); }

    private void DoSlideMoves()
    {
        int moves = Interlocked.Exchange(ref _pendingSlideMove, 0);
        if (moves == 0) return;
        object? appObj = GetActive("PowerPoint.Application");
        if (appObj == null) return;
        try
        {
            dynamic app = appObj;
            if ((int)app.SlideShowWindows.Count > 0)
            {
                dynamic view = app.SlideShowWindows.Item(1).View;
                for (int i = 0; i < Math.Abs(moves); i++) { if (moves > 0) view.Next(); else view.Previous(); }
            }
            else if ((int)app.Windows.Count > 0)
            {
                dynamic win = app.ActiveWindow;
                int count = win.Presentation.Slides.Count;
                int idx = Math.Clamp(Snapshot.SlideIndex + moves, 1, Math.Max(1, count));
                win.View.GotoSlide(idx);
            }
        }
        catch (Exception ex) { Log.Write("SlideMove", ex); }
        finally { Marshal.ReleaseComObject(appObj); }
    }

    private void Loop()
    {
        while (_run)
        {
            RunJobs();
            DoSlideMoves();
            try { Poll(); LastError = null; }
            catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; Log.Write("Poll", ex); }
            // release stale COM proxies (so PowerPoint can quit); they're all recent, so a young-generation pass is enough
            // and doesn't pause the whole app the way a full collection did every 3 s
            if (++_gcCounter % 30 == 0) { GC.Collect(1); GC.WaitForPendingFinalizers(); }
            _wake.WaitOne(100);     // a deck job wakes the loop at once
        }
    }

    private void Publish(PptSnapshot s)
    {
        if (s != Snapshot) { Snapshot = s; SnapshotChanged?.Invoke(s); }
    }

    private void Poll()
    {
        object? appObj = GetActive("PowerPoint.Application");
        if (appObj == null)
        {
            Publish(new PptSnapshot(false, false, false, IntPtr.Zero, "", 0, 0));
            ResetContent();
            return;
        }
        try
        {
            dynamic app = appObj;
            dynamic pres;
            int idx;
            bool inShow = false, ended = false;
            IntPtr hwnd = IntPtr.Zero;

            if ((int)app.SlideShowWindows.Count > 0)
            {
                dynamic ssw = app.SlideShowWindows.Item(1);
                pres = ssw.Presentation;
                hwnd = FindShowWindow();
                inShow = true;
                dynamic view = ssw.View;
                int state = view.State;
                if (state == 5) { ended = true; idx = 0; }
                else idx = (int)view.Slide.SlideIndex;
            }
            else
            {
                if ((int)app.Windows.Count == 0)
                {
                    Publish(new PptSnapshot(true, false, false, IntPtr.Zero, "", 0, 0));
                    ResetContent();
                    return;
                }
                dynamic win = app.ActiveWindow;
                pres = win.Presentation;
                idx = Snapshot.SlideIndex;
                try { idx = (int)win.View.Slide.SlideIndex; }
                catch { try { idx = (int)win.Selection.SlideRange.SlideIndex; } catch { } }
            }

            string presName = pres.FullName;
            int count = pres.Slides.Count;
            if (idx > count) idx = count;
            Publish(new PptSnapshot(true, inShow, ended, hwnd, presName, idx, count));

            string key = $"{presName}|{idx}|{inShow}|{ended}|{count}";
            bool slideChanged = key != _lastKey;
            bool checkNotes = slideChanged || (DateTime.UtcNow - _lastNotesCheck).TotalMilliseconds > 1000;

            if (slideChanged)
            {
                if (!inShow) ClearCache();
                // ---- next slide ----
                NextSlideInfo next;
                if (ended || idx <= 0) next = new NextSlideInfo(null, ended, 0);
                else
                {
                    int n = idx + 1;
                    while (n <= count && (int)pres.Slides.Item(n).SlideShowTransition.Hidden == -1) n++;
                    if (n > count) next = new NextSlideInfo(null, true, 0);
                    else next = new NextSlideInfo(Export(pres, presName, n), false, n);
                }
                NextChanged?.Invoke(next);
            }

            if (checkNotes)
            {
                _lastNotesCheck = DateTime.UtcNow;
                dynamic? body = (ended || idx <= 0) ? null : FindNotesBody(pres.Slides.Item(idx));
                string text = body == null ? "" : (string)body.TextFrame.TextRange.Text;
                if (slideChanged || text != _lastNotesText)
                {
                    _lastNotesText = text;
                    var doc = body == null ? NotesDoc.Empty : ReadNotes(body.TextFrame.TextRange, text);
                    NotesChanged?.Invoke(doc, idx, count, slideChanged);
                }
            }
            _lastKey = key;
        }
        finally
        {
            Marshal.ReleaseComObject(appObj);
        }
    }

    private void ResetContent()
    {
        if (_lastKey == "") return;
        _lastKey = "";
        _lastNotesText = "\0";
        ClearCache();
        NextChanged?.Invoke(new NextSlideInfo(null, false, 0));
        NotesChanged?.Invoke(NotesDoc.Empty, 0, 0, true);
    }

    private string? Export(dynamic pres, string presName, int slideIndex)
    {
        var (W, H) = _exportSize();
        string ck = $"{presName}|{slideIndex}|{W}x{H}";
        if (_exportCache.TryGetValue(ck, out var cached) && File.Exists(cached)) return cached;
        double sw = pres.PageSetup.SlideWidth, sh = pres.PageSetup.SlideHeight;
        int ew, eh;
        if (sw / sh > (double)W / H) { ew = W; eh = (int)Math.Round(W * sh / sw); }
        else { eh = H; ew = (int)Math.Round(H * sw / sh); }
        string path = Path.Combine(_tempDir, $"next_{Guid.NewGuid():N}.png");
        pres.Slides.Item(slideIndex).Export(path, "PNG", ew, eh);
        _exportCache[ck] = path;
        return path;
    }

    private void ClearCache()
    {
        foreach (var p in _exportCache.Values) TryDelete(p);
        _exportCache.Clear();
    }

    private static void TryDelete(string p) { try { File.Delete(p); } catch { } }

    private static dynamic? FindNotesBody(dynamic slide)
    {
        dynamic ph = slide.NotesPage.Shapes.Placeholders;
        int n = ph.Count;
        for (int i = 1; i <= n; i++)
        {
            dynamic s = ph.Item(i);
            if ((int)s.PlaceholderFormat.Type == 2 && (int)s.HasTextFrame == -1) return s; // ppPlaceholderBody
        }
        return null;
    }

    private static NotesDoc ReadNotes(dynamic tr, string text)
    {
        var plainParas = text.Split('\r');
        try
        {
            var list = new List<NotesParagraph>();
            for (int i = 1; i <= plainParas.Length; i++)
            {
                dynamic p = tr.Paragraphs(i, 1);
                int indent = p.IndentLevel;
                string? bullet = null;
                dynamic b = p.ParagraphFormat.Bullet;
                if ((int)b.Visible == -1)
                {
                    if ((int)b.Type == 2) bullet = $"{(int)b.Number}.";
                    else
                    {
                        int ch = b.Character;
                        bullet = ch > 32 && ch < 0xE000 ? ((char)ch).ToString() : "•";
                    }
                }
                var runs = new List<NotesRun>();
                int rc = p.Runs(-1, -1).Count;
                for (int r = 1; r <= rc && r <= 300; r++)
                {
                    dynamic run = p.Runs(r, 1);
                    string t = ((string)run.Text).TrimEnd('\r');
                    if (t.Length == 0) continue;
                    dynamic f = run.Font;
                    runs.Add(new NotesRun(t, (int)f.Bold == -1, (int)f.Italic == -1, (int)f.Underline == -1));
                }
                list.Add(new NotesParagraph(Math.Max(1, indent), bullet, runs));
            }
            return new NotesDoc(list, text);
        }
        catch
        {
            var list = plainParas.Select(t => new NotesParagraph(1, null, new List<NotesRun> { new(t, false, false, false) })).ToList();
            return new NotesDoc(list, text);
        }
    }

    // ---- slide show window lookup (SlideShowWindow.HWND is hidden from late binding) ----
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Rect r);
    private struct Rect { public int L, T, R, B; }

    private static IntPtr FindShowWindow()
    {
        var pids = System.Diagnostics.Process.GetProcessesByName("POWERPNT").Select(p => (uint)p.Id).ToHashSet();
        IntPtr best = IntPtr.Zero; long bestArea = 0;
        var sb = new System.Text.StringBuilder(64);
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!pids.Contains(pid) || !IsWindowVisible(h)) return true;
            sb.Clear(); GetClassName(h, sb, 64);
            if (sb.ToString() != "screenClass") return true;
            GetWindowRect(h, out var r);
            long area = (long)(r.R - r.L) * (r.B - r.T);
            if (area > bestArea) { bestArea = area; best = h; }
            return true;
        }, IntPtr.Zero);
        return best;
    }

    // ---- COM helpers ----
    [DllImport("ole32.dll", CharSet = CharSet.Unicode)] private static extern int CLSIDFromProgID(string progId, out Guid clsid);
    [DllImport("oleaut32.dll")] private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object? obj);

    private static object? GetActive(string progId)
    {
        if (CLSIDFromProgID(progId, out var clsid) != 0) return null;
        return GetActiveObject(ref clsid, IntPtr.Zero, out var o) == 0 ? o : FromWindow();
    }

    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(IntPtr h, uint id, ref Guid iid, [MarshalAs(UnmanagedType.IDispatch)] out object? o);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc p, IntPtr l);
    private static long _lastFromWindow;

    /// <summary>Office joins the running-object table only after its window first loses focus, so a PowerPoint that was opened
    /// and never clicked away from is invisible to GetActiveObject. Reach it through its document window instead.</summary>
    private static object? FromWindow()
    {
        long now = Environment.TickCount64;
        if (now - _lastFromWindow < 1000) return null; // fallback at most once a second while PowerPoint is missing
        _lastFromWindow = now;
        var pids = System.Diagnostics.Process.GetProcessesByName("POWERPNT").Select(p => (uint)p.Id).ToHashSet();
        if (pids.Count == 0) return null;
        IntPtr doc = IntPtr.Zero;
        var sb = new System.Text.StringBuilder(64);
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!pids.Contains(pid)) return true;
            EnumChildWindows(h, (c, _) => { sb.Clear(); GetClassName(c, sb, 64); if (sb.ToString() == "mdiClass") { doc = c; return false; } return true; }, IntPtr.Zero);
            return doc == IntPtr.Zero;
        }, IntPtr.Zero);
        if (doc == IntPtr.Zero) return null; // no deck open: nothing to show anyway
        var iid = new Guid("00020400-0000-0000-C000-000000000046"); // IDispatch
        if (AccessibleObjectFromWindow(doc, 0xFFFFFFF0 /* OBJID_NATIVEOM */, ref iid, out var w) != 0 || w == null) return null;
        try { return ((dynamic)w).Application; }
        catch { return null; }
        finally { Marshal.ReleaseComObject(w); }
    }

    public void Dispose()
    {
        _run = false;
        _thread.Join(3000);
        ClearCache();
    }
}
