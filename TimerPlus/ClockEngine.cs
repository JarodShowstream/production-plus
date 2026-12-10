using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows.Media;

namespace TimerPlus;

/// <summary>One line of a rendered clock: an optional small label, the time, an optional small suffix (AM/PM).</summary>
public sealed record FaceLine(string Label, string Value, string Suffix, Color Color);

/// <summary>Everything needed to draw one clock at one instant. Key changes only when the picture would change.</summary>
public sealed record ClockFace(string Kind, string Title, IReadOnlyList<FaceLine> Lines)
{
    public string Key => Title + "|" + string.Join("|", Lines.Select(l => $"{l.Label}~{l.Value}~{l.Suffix}~{l.Color}"));
}

/// <summary>Running state of the speaker timer, as shown on Companion buttons and the web remote.</summary>
public sealed record TimerStatus(string Text, bool Running, bool Over, string Level, int Seconds, double Duration, Color Color, double Left);

/// <summary>
/// The clocks' timing. Everything runs off a monotonic clock (Stopwatch), so a PC clock change never
/// jumps the timer; only time of day and countdown-to-time read the wall clock.
/// </summary>
public sealed class ClockEngine
{
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private readonly object _gate = new();
    private Settings _s;

    /// <summary>One running timer. Up = a stopwatch (Set is the goal for its colours); otherwise it counts down from Set.</summary>
    private sealed class Run
    {
        public bool Up, On;
        public double Anchor, Value, Set;
        public double At(double t) => On ? Value + (Up ? t - Anchor : Anchor - t) : Value;
        public void Hold(double t) { Value = At(t); Anchor = t; }
    }
    private readonly Dictionary<string, Run> _runs = new();

    /// <summary>Raised (on the calling thread) after any control change.</summary>
    public event Action? Changed;

    public ClockEngine(Settings s)
    {
        _s = s;
        double d = Math.Max(0, s.TimerSeconds);
        _runs[ClockKind.Timer] = new Run { Set = d, Value = d };
        Sync();
    }

    // ===================================================================== crash resume
    /// <summary>A timer as it stood at a wall-clock moment, so a restarted Timer+ can carry on from it.</summary>
    public sealed record LiveRun(bool Up, bool On, double Set, double Value, DateTime AtUtc);

    public Dictionary<string, LiveRun> Live()
    {
        lock (_gate) { double t = Now; var w = DateTime.UtcNow; return _runs.ToDictionary(k => k.Key, k => new LiveRun(k.Value.Up, k.Value.On, k.Value.Set, k.Value.At(t), w)); }
    }

    /// <summary>Put timers back where they were, counting the time Timer+ was down (a running countdown kept going).</summary>
    public void Resume(IReadOnlyDictionary<string, LiveRun> saved)
    {
        lock (_gate)
        {
            double t = Now;
            foreach (var (id, s) in saved)
            {
                if (!_runs.TryGetValue(id, out var r) || r.Up != s.Up) continue;
                double gone = Math.Max(0, (DateTime.UtcNow - s.AtUtc).TotalSeconds);
                r.Set = s.Set; r.On = s.On; r.Anchor = t;
                r.Value = s.On ? s.Value + (s.Up ? gone : -gone) : s.Value;
            }
        }
        Changed?.Invoke();
    }

    public void ApplySettings(Settings s)
    {
        lock (_gate) { _s = s; Sync(); }
        Changed?.Invoke();
    }

    /// <summary>A Run for every added timer that counts; a timer switched between up and down starts afresh.</summary>
    private void Sync()
    {
        var clocks = _s.Clocks;
        foreach (var c in clocks.Where(c => c.Mode is TimerMode.Down or TimerMode.Up))
        {
            bool up = c.Mode == TimerMode.Up;
            if (!_runs.TryGetValue(c.Kind, out var r) || r.Up != up) _runs[c.Kind] = new Run { Up = up, Set = c.Seconds, Value = up ? 0 : c.Seconds };
        }
        foreach (var id in _runs.Keys.Where(k => k != ClockKind.Timer && !clocks.Any(c => c.Kind == k && (c.Mode is TimerMode.Down or TimerMode.Up))).ToList()) _runs.Remove(id);
    }

    // ===================================================================== control
    /// <summary>Change one timer. False when there is no such timer, or it only follows the time of day.</summary>
    private bool Mutate(string id, Action<Run, double> a)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var r)) return false;
            a(r, Now);
        }
        Changed?.Invoke();
        return true;
    }

    public bool Start(string id) => Mutate(id, (r, t) => { if (!r.On) { r.Anchor = t; r.On = true; } });
    public bool Pause(string id) => Mutate(id, (r, t) => { r.Hold(t); r.On = false; });
    public bool Toggle(string id) => Mutate(id, (r, t) => { r.Hold(t); r.On = !r.On; });
    /// <summary>Stop and go back to the set time (vMix "Stop"); a stopwatch goes back to 0.</summary>
    public bool Stop(string id) => Mutate(id, (r, t) => { r.On = false; r.Value = r.Up ? 0 : r.Set; });
    /// <summary>Back to the set time (or 0); keeps running if it was.</summary>
    public bool Reset(string id) => Mutate(id, (r, t) => { r.Value = r.Up ? 0 : r.Set; r.Anchor = t; });
    /// <summary>Program a new time. A running countdown carries on from it; a stopwatch only changes its goal.</summary>
    public bool Set(string id, double seconds) => Mutate(id, (r, t) =>
    {
        seconds = Math.Clamp(Math.Round(seconds), 0, 100 * 3600);
        r.Set = seconds;
        if (!r.Up) { r.Value = seconds; r.Anchor = t; }
        if (id == ClockKind.Timer) _s.TimerSeconds = seconds; else if (_s.Find(id) is { } c) c.Seconds = seconds;
    });
    public bool Adjust(string id, double seconds) => Mutate(id, (r, t) =>
    {
        r.Hold(t); r.Value += seconds;
        if ((r.Up || !r.On) && r.Value < 0) r.Value = 0;
    });
    /// <summary>Put a countdown at this many seconds left without changing its set time.</summary>
    public bool SetRemaining(string id, double seconds) => Mutate(id, (r, t) => { if (!r.Up) { r.Value = Math.Max(0, seconds); r.Anchor = t; } });

    public void TimerSet(double seconds) => Set(ClockKind.Timer, seconds);
    public void TimerStart() => Start(ClockKind.Timer);
    public void TimerPause() => Pause(ClockKind.Timer);
    public void TimerToggle() => Toggle(ClockKind.Timer);
    public void TimerStop() => Stop(ClockKind.Timer);
    public void TimerReset() => Reset(ClockKind.Timer);
    public void TimerAdjust(double seconds) => Adjust(ClockKind.Timer, seconds);

    public bool SetTarget(string id, string text)
    {
        if (!TryParseTimeOfDay(text, out var t)) return false;
        lock (_gate)
        {
            if (_s.Find(id) is not { Mode: TimerMode.ToTime } c) return false;
            c.Target = t.ToString(@"hh\:mm\:ss");
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>The id a remote command means: "countup" / "totime" pick the first of that mode, "custom" takes an id or a name.</summary>
    public string? IdOf(string target, string idOrName) => target switch
    {
        "countup" => _s.First(TimerMode.Up),
        "totime" => _s.First(TimerMode.ToTime),
        _ => _s.Clocks.FirstOrDefault(c => c.Custom && c.Kind == idOrName) ?? _s.Clocks.FirstOrDefault(c => c.Custom && c.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase)),
    } is { } c ? c.Kind : null;

    public bool Running(string id) { lock (_gate) return _runs.TryGetValue(id, out var r) && r.On; }

    // ===================================================================== timing
    /// <summary>
    /// The next instant (monotonic seconds) at which any clock's picture can change: wall-clock half seconds,
    /// and the half-second points of the timer and count-up (half seconds so the over-time flash lands on time).
    /// </summary>
    public double NextBoundary(double t)
    {
        lock (_gate)
        {
            var wall = DateTime.Now;
            double frac = wall.TimeOfDay.TotalSeconds % 0.5;
            double next = t + (0.5 - frac);
            foreach (var r in _runs.Values)
            {
                if (!r.On) continue;
                double v = r.At(t);
                // next half second this one passes, going up or down
                next = Math.Min(next, r.Up ? t + (Math.Floor(v * 2 + 1e-9) / 2 + 0.5 - v) : t + (v - (Math.Ceiling(v * 2 - 1e-9) / 2 - 0.5)));
            }
            return next;
        }
    }

    // ===================================================================== faces
    public TimerStatus Timer(double t)
    {
        lock (_gate)
        {
            var run = _runs[ClockKind.Timer];
            double r = run.At(t);
            var (text, over, level, secs) = Countdown(r, _s.WarnAtMin, _s.DangerAtMin);
            return new TimerStatus(text, run.On, over, level, secs, run.Set, LevelColor(level, r), r);
        }
    }

    public ClockFace Face(string kind, double t)
    {
        lock (_gate)
        {
            var cfg = _s.Find(kind);
            if (cfg == null) return new ClockFace(kind, "", new[] { new FaceLine("", "", "", Colors.White) });   // just removed
            string title = cfg.Title?.Trim() ?? "";
            var wall = DateTime.Now.AddSeconds(t - Now);
            Color normal = Parse(_s.ColorNormal, Colors.White);
            if (cfg.Custom) return new ClockFace(kind, title, new[] { Line(cfg, t, wall) });
            if (kind == ClockKind.Timer)
            {
                var s = Timer(t);
                return new ClockFace(kind, title, new[] { new FaceLine("", s.Text, "", s.Color) });
            }
            var (v, suf) = Tod(wall);
            if (kind == ClockKind.TimeOfDay) return new ClockFace(kind, title, new[] { new FaceLine("", v, suf, normal) });
            // production board
            var tm = Timer(t);
            var lines = new List<FaceLine> { new("TIME", v, suf, normal), new("TIMER", tm.Text, "", tm.Color) };
            if (_s.First(TimerMode.Up) is { } up) lines.Add(Line(up, t, wall) with { Label = "ELAPSED" });
            return new ClockFace(kind, title, lines);
        }
    }

    /// <summary>The time and colour of an added timer.</summary>
    private FaceLine Line(ClockConfig c, double t, DateTime wall)
    {
        Color solid = Parse(c.Color, Colors.White);
        if (c.Mode == TimerMode.ToTime)
        {
            var (text, level) = ToTime(ToTargetSeconds(wall, c), c);
            return new FaceLine("", text, "", c.ColorChange ? ScaleColor(level, 0) : solid);
        }
        if (!_runs.TryGetValue(c.Kind, out var run)) return new FaceLine("", "", "", solid);
        double v = run.At(t);
        if (run.Up)
        {
            double left = run.Set - v;
            return new FaceLine("", Fmt((long)Math.Floor(v + 1e-6)), "", c.ColorChange && run.Set > 0 ? ScaleColor(Countdown(left, c.WarnAtMin, c.DangerAtMin).level, left) : solid);
        }
        var d = Countdown(v, c.WarnAtMin, c.DangerAtMin);
        return new FaceLine("", d.text, "", c.ColorChange ? ScaleColor(d.level, v) : solid);
    }

    /// <summary>State for remotes / Companion. Only changes when something visible changes.</summary>
    public string StateJson(double t, IReadOnlyDictionary<string, bool> enabled)
    {
        var tm = Timer(t);
        var tod = Face(ClockKind.TimeOfDay, t).Lines[0];
        ClockConfig? up = _s.First(TimerMode.Up), to = _s.First(TimerMode.ToTime);
        string upText = "", toText = "", toLevel = "", target = "";
        bool done = false;
        if (up != null) upText = Face(up.Kind, t).Lines[0].Value;
        if (to != null)
            lock (_gate)
            {
                double r = ToTargetSeconds(DateTime.Now.AddSeconds(t - Now), to);
                (toText, toLevel) = ToTime(r, to);
                done = r <= 1e-6;
                target = ShortTime(to.Target);
            }
        return JsonSerializer.Serialize(new
        {
            t = "timer",
            timer = new
            {
                text = tm.Text, running = tm.Running, over = tm.Over, level = tm.Level, seconds = tm.Seconds, duration = tm.Duration,
                durationText = Fmt((long)tm.Duration), color = Hex(tm.Color),
                state = tm.Over ? (tm.Running ? "over" : "over-paused") : tm.Running ? "running" : tm.Seconds == (int)Math.Round(tm.Duration) ? "stopped" : "paused"
            },
            countup = new { text = upText, running = up != null && Running(up.Kind) },
            totime = new { text = toText, over = false, done, level = toLevel, target },
            tod = new { text = tod.Value + (tod.Suffix.Length > 0 ? " " + tod.Suffix : "") },
            timers = _s.Clocks.Where(c => c.Custom).Select(c =>
            {
                var l = Face(c.Kind, t).Lines[0];
                return new { id = c.Kind, name = c.Name, mode = c.Mode, text = l.Value, color = Hex(l.Color), running = Running(c.Kind), target = c.Mode == TimerMode.ToTime ? ShortTime(c.Target) : "" };
            }),
            enabled,
            presets = _s.PresetMinutes(),
        });
    }

    // ===================================================================== helpers
    /// <summary>Counting down shows whole seconds rounded up (a fresh 10:00 reads 10:00); from zero it shows +0:00, +0:01 …</summary>
    private (string text, bool over, string level, int secs) Countdown(double r, double warnMin, double dangerMin)
    {
        if (r > 1e-6)
        {
            long s = (long)Math.Ceiling(r - 1e-6);
            string level = s > warnMin * 60 ? "green" : s > dangerMin * 60 ? "yellow" : "red";
            return (Fmt(s), false, level, (int)s);
        }
        long o = (long)Math.Floor(-r + 1e-6);
        return ("+" + Fmt(o), true, "over", -(int)o);
    }

    /// <summary>Countdown to a time of day: stops and holds at 00:00, never counts up.</summary>
    private (string text, string level) ToTime(double r, ClockConfig c)
    {
        if (r <= 1e-6) return (Fmt(0), "red");
        var (text, _, level, _) = Countdown(r, c.WarnAtMin, c.DangerAtMin);
        return (text, level);
    }

    private Color LevelColor(string level, double r) => _s.ColorChange ? ScaleColor(level, r) : Parse(_s.ColorNormal, Colors.White);

    private Color ScaleColor(string level, double r)
    {
        return level switch
        {
            "green" => Parse(_s.ColorGreen, Colors.LimeGreen),
            "yellow" => Parse(_s.ColorYellow, Colors.Gold),
            "red" => Parse(_s.ColorRed, Colors.Red),
            _ => _s.FlashOver && ((long)Math.Floor(-r * 2 + 1e-6)) % 2 == 1 ? Parse(_s.ColorYellow, Colors.Gold) : Parse(_s.ColorRed, Colors.Red),
        };
    }

    public string Fmt(long s)
    {
        if (s < 0) s = 0;
        long h = s / 3600, m = s / 60 % 60, sec = s % 60;
        if (_s.Format == "hms") return $"{h:00}:{m:00}:{sec:00}";
        return h > 0 ? $"{h}:{m:00}:{sec:00}" : $"{m:00}:{sec:00}";
    }

    private (string value, string suffix) Tod(DateTime wall)
    {
        if (_s.Use24h) return (wall.ToString(_s.TodSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture), "");
        return (wall.ToString(_s.TodSeconds ? "h:mm:ss" : "h:mm", CultureInfo.InvariantCulture), wall.Hour < 12 ? "AM" : "PM");
    }

    /// <summary>Seconds until the target time of day (negative once passed); more than 12 h ago means tomorrow's.</summary>
    private static double ToTargetSeconds(DateTime wall, ClockConfig c)
    {
        if (!TryParseTimeOfDay(c.Target, out var target)) return 0;
        double r = (target - wall.TimeOfDay).TotalSeconds;
        if (r < -12 * 3600) r += 24 * 3600;
        else if (r > 12 * 3600) r -= 24 * 3600;
        return r;
    }

    /// <summary>19:30:00 as 19:30; the seconds only when there are some.</summary>
    public static string ShortTime(string text) => !TryParseTimeOfDay(text, out var t) ? text : t.ToString(t.Seconds == 0 ? @"hh\:mm" : @"hh\:mm\:ss");

    public static bool TryParseTimeOfDay(string? text, out TimeSpan t)
    {
        t = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[] fmts = { "H:mm", "H:mm:ss", "h:mm tt", "h:mm:ss tt", "h:mmtt", "htt", "h tt", "HHmm" };
        if (DateTime.TryParseExact(text.Trim().ToUpperInvariant(), fmts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) { t = d.TimeOfDay; return true; }
        return false;
    }

    /// <summary>"5" = 5 minutes, "90s", "1:30" = 1 min 30 s, "1:00:00" = 1 hour.</summary>
    public static bool TryParseDuration(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim().ToLowerInvariant();
        var inv = CultureInfo.InvariantCulture;
        if (text.EndsWith("s") && double.TryParse(text[..^1], NumberStyles.Float, inv, out var ss)) { seconds = ss; return ss >= 0; }
        if (text.EndsWith("m") && double.TryParse(text[..^1], NumberStyles.Float, inv, out var mm)) { seconds = mm * 60; return mm >= 0; }
        if (text.EndsWith("h") && double.TryParse(text[..^1], NumberStyles.Float, inv, out var hh)) { seconds = hh * 3600; return hh >= 0; }
        var parts = text.Split(':');
        if (parts.Length == 1) { if (double.TryParse(parts[0], NumberStyles.Float, inv, out var m)) { seconds = m * 60; return m >= 0; } return false; }
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, inv, out var v) || v < 0) return false;
            total = total * 60 + v;
        }
        seconds = total;
        return true;
    }

    public static Color Parse(string? hex, Color fallback)
    {
        try { return string.IsNullOrWhiteSpace(hex) ? fallback : (Color)ColorConverter.ConvertFromString(hex); } catch { return fallback; }
    }

    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
