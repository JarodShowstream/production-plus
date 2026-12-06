using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows.Input;
using PptNdi.Ppt;

namespace PptNdi;

/// <summary>
/// Clicker (e.g. PerfectCue Micro on its normal Right / Left keys). PPT+ only takes the keys while a slide show runs here:
/// on air with PowerPoint in front it steps aside (PowerPoint gets the real keypress); on air with another window in front it
/// moves the slides itself; off air in vMix it swallows them so a preloaded deck stays put. If PPT+ closes, Windows frees
/// the keys and the clicker works as before. Keys live on their own thread so a busy PPT+ window can't delay a click.
/// </summary>
public sealed class Clicker : IDisposable
{
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG m, IntPtr h, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjects(uint n, IntPtr handles, bool all, uint ms, uint mask);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    private const uint WM_HOTKEY = 0x0312, MOD_ALT = 1, MOD_CTRL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    private sealed record Config(bool On, (uint, uint)? Next, (uint, uint)? Back, string NextText, string BackText, bool Gate, int Input);

    private readonly Func<PptMonitor?> _monitor;
    private readonly VmixTally _tally = new();
    private readonly Thread _thread;
    private volatile bool _run = true, _paused;
    private volatile Config _cfg = new(false, null, null, "", "", false, 0);
    private volatile string _mode = "Off", _keyError = "", _last = "";
    private IntPtr _fg; private bool _fgPpt;          // thread-only cache of the foreground window check

    public Clicker(Func<PptMonitor?> monitor)
    {
        _monitor = monitor;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Clicker keys" };
        _thread.Start();
    }

    public void Apply(Settings s)
    {
        _cfg = new(s.ClickerEnabled, Parse(s.ClickerNext), Parse(s.ClickerBack), s.ClickerNext, s.ClickerBack, s.ClickerEnabled && s.ClickerVmix, s.ClickerVmixInput);
        _tally.Configure(_cfg.Gate ? s.ClickerVmixHost.Trim() : "", s.ClickerVmixInput);
    }

    /// <summary>While a key box is being set, the keys are left alone so the clicker can type into it.</summary>
    public void Pause(bool on) => _paused = on;

    /// <summary>Fails open: if vMix can't be reached, this PC counts as on air (a stuck live deck is worse than a moved preload).</summary>
    private bool OnAir => !_cfg.Gate || !_tally.Connected || _tally.State == '1';

    private void Loop()
    {
        Config? held = null;
        while (_run)
        {
            while (PeekMessage(out var m, IntPtr.Zero, 0, 0, 1))
                if (m.message == WM_HOTKEY && held != null) Press((int)m.wParam == 1 ? 1 : -1);
            var c = _cfg;
            bool want = Want(c);
            if (held != null && (!want || !ReferenceEquals(held, c))) { UnregisterHotKey(IntPtr.Zero, 1); UnregisterHotKey(IntPtr.Zero, 2); held = null; }
            if (want && held == null)
            {
                var bad = new List<string>();
                if (!(c.Next is var (m1, v1) && RegisterHotKey(IntPtr.Zero, 1, m1 | MOD_NOREPEAT, v1))) bad.Add(c.NextText);
                if (!(c.Back is var (m2, v2) && RegisterHotKey(IntPtr.Zero, 2, m2 | MOD_NOREPEAT, v2))) bad.Add(c.BackText);
                _keyError = bad.Count == 0 ? "" : "Can't take " + string.Join(" or ", bad.Select(k => k.Length == 0 ? "an empty key" : k)) + " (another program has it, or it isn't a key). ";
                held = c;
            }
            MsgWaitForMultipleObjects(0, IntPtr.Zero, false, 30, 0x04FF);   // wakes at once for a hotkey, else every 30 ms
        }
        UnregisterHotKey(IntPtr.Zero, 1); UnregisterHotKey(IntPtr.Zero, 2);
    }

    /// <summary>Whether PPT+ should hold the keys right now; also sets the status line.</summary>
    private bool Want(Config c)
    {
        var snap = _monitor()?.Snapshot;
        string tally = c.Gate && !_tally.Connected ? " (can't reach vMix: counted as on air)" : "";
        var (r, mode) = Decide(c.On, _paused, snap is { InShow: true }, OnAir, () => PowerPointInFront(), c.Input);
        if (r || mode.StartsWith("On air")) mode += tally;
        _mode = mode;
        return r;
    }

    /// <summary>The rules, in order. pptInFront is only asked when it matters (it looks up a process).</summary>
    public static (bool hold, string mode) Decide(bool on, bool paused, bool inShow, bool onAir, Func<bool> pptInFront, int input)
    {
        if (!on) return (false, "Off");
        if (paused) return (false, "Press the clicker button now.");
        if (!inShow) return (false, "No slide show here: the clicker's keys go to whatever window is in front, as normal.");
        if (!onAir) return (true, $"vMix input {input} is off air: the clicker is blocked on this PC, the preloaded deck stays put.");
        if (pptInFront()) return (false, "On air, PowerPoint in front: the clicker drives PowerPoint directly.");
        return (true, "On air, another window in front: PPT+ moves the slides.");
    }

    private bool PowerPointInFront()
    {
        var fg = GetForegroundWindow();
        if (fg != _fg)
        {
            _fg = fg;
            GetWindowThreadProcessId(fg, out var pid);
            try { _fgPpt = pid != 0 && System.Diagnostics.Process.GetProcessById((int)pid).ProcessName.Equals("POWERPNT", StringComparison.OrdinalIgnoreCase); }
            catch { _fgPpt = false; }
        }
        return _fgPpt;
    }

    private void Press(int dir)
    {
        bool go = OnAir;
        if (go) _monitor()?.RequestSlideMove(dir);
        _last = $"{DateTime.Now:HH:mm:ss} {(dir > 0 ? "Next" : "Back")}{(go ? " sent to PowerPoint" : " blocked (off air)")}";
    }

    public string Status => _mode == "Off" ? "Off" : _keyError + _mode + (_last.Length > 0 ? "  Last click PPT+ handled: " + _last : "");

    // ---- keys as text: "Right", "F13", "Ctrl+Alt+Right" ----
    public static (uint mods, uint vk)? Parse(string text)
    {
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !Enum.TryParse<Key>(parts[^1], true, out var key) || key == Key.None) return null;
        uint mods = 0;
        foreach (var p in parts[..^1])
            mods |= p.ToLowerInvariant() switch { "ctrl" => MOD_CTRL, "alt" => MOD_ALT, "shift" => MOD_SHIFT, "win" => MOD_WIN, _ => 0x8000 };
        if ((mods & 0x8000) != 0) return null;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        return vk == 0 ? null : (mods, (uint)vk);
    }

    public static string? Format(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None) return null;
        var m = Keyboard.Modifiers;
        return (m.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (m.HasFlag(ModifierKeys.Alt) ? "Alt+" : "")
             + (m.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + (m.HasFlag(ModifierKeys.Windows) ? "Win+" : "") + key;
    }

    public void Dispose() { _run = false; _thread.Join(500); _tally.Configure("", 0); }
}

/// <summary>vMix tally over its TCP API (port 8099). Read-only: it never sends vMix a command that changes anything.</summary>
public sealed class VmixTally
{
    private CancellationTokenSource? _cts;
    private string _host = ""; private int _input;
    private long _lastReply;                       // ticks; asked again every 2 s so a vanished vMix PC shows up within 5 s
    public volatile char State = '0';              // 0 off, 1 program, 2 preview
    public bool Connected => DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastReply) < TimeSpan.TicksPerSecond * 5;

    public void Configure(string host, int input)
    {
        if (host == _host && input == _input) return;
        _cts?.Cancel(); _cts = null;
        _host = host; _input = input; State = '0'; Interlocked.Exchange(ref _lastReply, 0);
        if (host.Length == 0 || input < 1) return;
        _cts = new CancellationTokenSource();
        _ = Run(host, input, _cts.Token);
    }

    private async Task Run(string host, int input, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var c = new TcpClient();
                using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct)) { t.CancelAfter(3000); await c.ConnectAsync(host, 8099, t.Token); }
                using var st = c.GetStream();
                using var w = new StreamWriter(st) { AutoFlush = true, NewLine = "\r\n" };
                using var r = new StreamReader(st);
                await w.WriteLineAsync("SUBSCRIBE TALLY");
                _ = Task.Run(async () =>
                {
                    try { while (!ct.IsCancellationRequested && c.Connected) { await Task.Delay(2000, ct); await w.WriteLineAsync("TALLY"); } } catch { }
                });
                while (await r.ReadLineAsync(ct) is { } line)
                {
                    if (!line.StartsWith("TALLY OK ")) continue;
                    var t = line[9..].Trim();
                    State = input <= t.Length ? t[input - 1] : '0';
                    Interlocked.Exchange(ref _lastReply, DateTime.UtcNow.Ticks);
                }
            }
            catch when (!ct.IsCancellationRequested) { }
            catch { return; }
            try { await Task.Delay(2000, ct); } catch { return; }
        }
    }
}
