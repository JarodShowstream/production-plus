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

/// <summary>Running state of the main timer, as shown on Companion buttons and the web remote.</summary>
public sealed record TimerStatus(string Text, bool Running, bool Over, string Level, int Seconds, double Duration, Color Color);

/// <summary>
/// The clocks' timing. Everything runs off a monotonic clock (Stopwatch), so a PC clock change never
/// jumps the timer; only time of day and countdown-to-time read the wall clock.
/// </summary>
public sealed class ClockEngine
{
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private readonly object _gate = new();
    private Settings _s;

    // main countdown
    private bool _tRun;
    private double _tAnchor, _tRemainAtAnchor, _tDuration;
    // count up
    private bool _cRun;
    private double _cAnchor, _cElapsedAtAnchor;
    // countdown to time
    private TimeSpan _target = new(19, 30, 0);

    /// <summary>Raised (on the calling thread) after any control change.</summary>
    public event Action? Changed;

    public ClockEngine(Settings s)
    {
        _s = s;
        _tDuration = _tRemainAtAnchor = Math.Max(0, s.TimerSeconds);
        if (TryParseTimeOfDay(s.TargetTime, out var t)) _target = t;
    }

    public void ApplySettings(Settings s)
    {
        lock (_gate)
        {
            _s = s;
            if (TryParseTimeOfDay(s.TargetTime, out var t)) _target = t;
        }
        Changed?.Invoke();
    }

    // ===================================================================== control
    private void Mutate(Action a) { lock (_gate) a(); Changed?.Invoke(); }

    private double Remaining(double t) => _tRun ? _tRemainAtAnchor - (t - _tAnchor) : _tRemainAtAnchor;
    private double Elapsed(double t) => _cRun ? _cElapsedAtAnchor + (t - _cAnchor) : _cElapsedAtAnchor;

    /// <summary>Program a new duration. If the timer is running it carries on from the new value.</summary>
    public void TimerSet(double seconds) => Mutate(() =>
    {
        seconds = Math.Clamp(Math.Round(seconds), 0, 100 * 3600);
        _tDuration = seconds; _tRemainAtAnchor = seconds; _tAnchor = Now;
        _s.TimerSeconds = seconds;
    });
    public void TimerStart() => Mutate(() => { if (!_tRun) { _tRemainAtAnchor = Remaining(Now); _tAnchor = Now; _tRun = true; } });
    public void TimerPause() => Mutate(() => { if (_tRun) { _tRemainAtAnchor = Remaining(Now); _tRun = false; } });
    public void TimerToggle() { bool run; lock (_gate) run = _tRun; if (run) TimerPause(); else TimerStart(); }
    /// <summary>Stop and go back to the programmed duration (vMix "Stop").</summary>
    public void TimerStop() => Mutate(() => { _tRun = false; _tRemainAtAnchor = _tDuration; });
    /// <summary>Back to the programmed duration; keeps running if it was.</summary>
    public void TimerReset() => Mutate(() => { _tRemainAtAnchor = _tDuration; _tAnchor = Now; });
    public void TimerAdjust(double seconds) => Mutate(() =>
    {
        double t = Now; _tRemainAtAnchor = Remaining(t) + seconds; _tAnchor = t;
        if (!_tRun && _tRemainAtAnchor < 0) _tRemainAtAnchor = 0;
    });

    public void CountStart() => Mutate(() => { if (!_cRun) { _cAnchor = Now; _cRun = true; } });
    public void CountPause() => Mutate(() => { if (_cRun) { _cElapsedAtAnchor = Elapsed(Now); _cRun = false; } });
    public void CountToggle() { bool run; lock (_gate) run = _cRun; if (run) CountPause(); else CountStart(); }
    public void CountReset() => Mutate(() => { _cElapsedAtAnchor = 0; _cAnchor = Now; });
    public void CountStop() => Mutate(() => { _cRun = false; _cElapsedAtAnchor = 0; });

    public bool SetTarget(string text)
    {
        if (!TryParseTimeOfDay(text, out var t)) return false;
        Mutate(() => { _target = t; _s.TargetTime = t.ToString(@"hh\:mm\:ss"); });
        return true;
    }

    public bool TimerRunning { get { lock (_gate) return _tRun; } }
    public bool CountRunning { get { lock (_gate) return _cRun; } }
    public double TimerDuration { get { lock (_gate) return _tDuration; } }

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
            if (_tRun)
            {
                double r = Remaining(t);
                double rb = Math.Ceiling(r * 2 - 1e-9) / 2 - 0.5;          // next lower half-second of remaining
                next = Math.Min(next, t + (r - rb));
            }
            if (_cRun)
            {
                double e = Elapsed(t);
                double eb = Math.Floor(e * 2 + 1e-9) / 2 + 0.5;
                next = Math.Min(next, t + (eb - e));
            }
            return next;
        }
    }

    // ===================================================================== faces
    public TimerStatus Timer(double t)
    {
        lock (_gate)
        {
            double r = Remaining(t);
            var (text, over, level, secs) = Countdown(r);
            return new TimerStatus(text, _tRun, over, level, secs, _tDuration, LevelColor(level, r));
        }
    }

    public ClockFace Face(string kind, double t)
    {
        lock (_gate)
        {
            string title = _s.Clock(kind).Title?.Trim() ?? "";
            var wall = DateTime.Now.AddSeconds(t - Now);
            Color normal = Parse(_s.ColorNormal, Colors.White);
            switch (kind)
            {
                case ClockKind.Timer:
                {
                    double r = Remaining(t);
                    var (text, _, level, _) = Countdown(r);
                    return new ClockFace(kind, title, new[] { new FaceLine("", text, "", LevelColor(level, r)) });
                }
                case ClockKind.ToTime:
                {
                    double r = ToTargetSeconds(wall);
                    var (text, _, level, _) = Countdown(r);
                    return new ClockFace(kind, title, new[] { new FaceLine("", text, "", LevelColor(level, r)) });
                }
                case ClockKind.TimeOfDay:
                {
                    var (v, suf) = Tod(wall);
                    return new ClockFace(kind, title, new[] { new FaceLine("", v, suf, normal) });
                }
                case ClockKind.CountUp:
                    return new ClockFace(kind, title, new[] { new FaceLine("", Fmt((long)Math.Floor(Elapsed(t) + 1e-9)), "", normal) });
                default: // production board
                {
                    var (v, suf) = Tod(wall);
                    double r = Remaining(t);
                    var (text, _, level, _) = Countdown(r);
                    return new ClockFace(kind, title, new[]
                    {
                        new FaceLine("TIME", v, suf, normal),
                        new FaceLine("TIMER", text, "", LevelColor(level, r)),
                        new FaceLine("ELAPSED", Fmt((long)Math.Floor(Elapsed(t) + 1e-9)), "", normal),
                    });
                }
            }
        }
    }

    /// <summary>State for remotes / Companion. Only changes when something visible changes.</summary>
    public string StateJson(double t, IReadOnlyDictionary<string, bool> enabled)
    {
        var tm = Timer(t);
        ClockFace cu = Face(ClockKind.CountUp, t), tt = Face(ClockKind.ToTime, t), tod = Face(ClockKind.TimeOfDay, t);
        bool cRun; double ttR; string target;
        lock (_gate) { cRun = _cRun; ttR = ToTargetSeconds(DateTime.Now.AddSeconds(t - Now)); target = _target.ToString(@"hh\:mm"); }
        var ttc = Countdown(ttR);
        return JsonSerializer.Serialize(new
        {
            t = "timer",
            timer = new
            {
                text = tm.Text, running = tm.Running, over = tm.Over, level = tm.Level, seconds = tm.Seconds, duration = tm.Duration,
                durationText = Fmt((long)tm.Duration), color = Hex(tm.Color),
                state = tm.Over ? (tm.Running ? "over" : "over-paused") : tm.Running ? "running" : tm.Seconds == (int)Math.Round(tm.Duration) ? "stopped" : "paused"
            },
            countup = new { text = cu.Lines[0].Value, running = cRun },
            totime = new { text = tt.Lines[0].Value, over = ttc.over, level = ttc.level, target },
            tod = new { text = tod.Lines[0].Value + (tod.Lines[0].Suffix.Length > 0 ? " " + tod.Lines[0].Suffix : "") },
            enabled,
            presets = _s.PresetMinutes(),
        });
    }

    // ===================================================================== helpers
    /// <summary>Counting down shows whole seconds rounded up (a fresh 10:00 reads 10:00); from zero it shows +0:00, +0:01 …</summary>
    private (string text, bool over, string level, int secs) Countdown(double r)
    {
        if (r > 1e-6)
        {
            long s = (long)Math.Ceiling(r - 1e-6);
            string level = s > _s.WarnAtMin * 60 ? "green" : s > _s.DangerAtMin * 60 ? "yellow" : "red";
            return (Fmt(s), false, level, (int)s);
        }
        long o = (long)Math.Floor(-r + 1e-6);
        return ("+" + Fmt(o), true, "over", -(int)o);
    }

    private Color LevelColor(string level, double r)
    {
        if (!_s.ColorChange) return Parse(_s.ColorNormal, Colors.White);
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
    private double ToTargetSeconds(DateTime wall)
    {
        double r = (_target - wall.TimeOfDay).TotalSeconds;
        if (r < -12 * 3600) r += 24 * 3600;
        else if (r > 12 * 3600) r -= 24 * 3600;
        return r;
    }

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
