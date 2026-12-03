using System.Text.Json;

namespace TimerPlus;

/// <summary>The clocks Timer+ can send. Each one is its own NDI source, created only while it is switched on.</summary>
public static class ClockKind
{
    public const string Timer = "timer";          // the speaker timer (vMix-style): counts to 0, then +00:01, +00:02 …
    public const string TimeOfDay = "tod";
    public const string Production = "production"; // board: time of day, speaker timer and count-up together
    // ids of the two timers every install starts with. Older versions had them built in, so Companion buttons and vMix inputs rely on them.
    public const string ToTime = "totime";
    public const string CountUp = "countup";

    /// <summary>Always there. Everything else is a timer the user added.</summary>
    public static readonly string[] Fixed = { Timer, Production, TimeOfDay };

    public static string Title(string kind) => kind switch
    {
        Timer => "Speaker timer",
        TimeOfDay => "Time of day",
        Production => "Production clock",
        _ => kind
    };
}

/// <summary>What an added timer does.</summary>
public static class TimerMode
{
    public const string Down = "down";        // like the speaker timer: to 0, then over time
    public const string Up = "up";            // stopwatch
    public const string ToTime = "totime";    // down to a time of day; holds at 00:00
}

public sealed class ClockConfig
{
    public string Kind { get; set; } = ClockKind.Timer;   // one of ClockKind.Fixed, or an added timer's id
    public bool Enabled { get; set; }
    public string NdiName { get; set; } = "";
    public string Title { get; set; } = "";          // optional label above the time, in the picture

    // ---- added timers only ----
    public string Mode { get; set; } = "";           // TimerMode; empty = a fixed clock
    public string Name { get; set; } = "";
    public double Seconds { get; set; } = 300;       // down: start from here. up: the goal the colours work towards (0 = none)
    public string Target { get; set; } = "19:30";
    public bool ColorChange { get; set; } = true;
    public string Color { get; set; } = "#FFFFFF";   // when ColorChange is off
    public double WarnAtMin { get; set; } = 2;
    public double DangerAtMin { get; set; } = 1;

    [System.Text.Json.Serialization.JsonIgnore] public bool Custom => Mode.Length > 0;
    [System.Text.Json.Serialization.JsonIgnore] public string Display => Custom ? Name : ClockKind.Title(Kind);
}

public sealed class Settings
{
    // ---- clocks ----
    public List<ClockConfig> Clocks { get; set; } = new();
    public string Presets { get; set; } = "1, 3, 5, 10, 15, 30, 60";   // minutes, for the preset buttons
    public double TimerSeconds { get; set; } = 300;                    // last programmed duration
    public bool HasCustomTimers { get; set; }                          // false = saved by a version with a fixed list of clocks
    public string TargetTime { get; set; } = "19:30";                  // read once, when those are converted
    public bool Use24h { get; set; }
    public bool TodSeconds { get; set; } = true;
    public string Format { get; set; } = "auto";                       // auto = MM:SS under an hour | hms = always H:MM:SS

    // ---- colours ----
    public bool ColorChange { get; set; } = true;
    public double WarnAtMin { get; set; } = 10;      // green until here …
    public double DangerAtMin { get; set; } = 5;     // … yellow until here, then red to 0
    public bool FlashOver { get; set; } = true;      // over time: flash red / yellow
    public bool? ToTimeColorChange { get; set; }     // countdown to time: green / yellow / red, or one solid colour (both read once, when an older version's clocks are converted)
    public string ToTimeColor { get; set; } = "#FFFFFF";
    public string ColorNormal { get; set; } = "#FFFFFF";
    public string ColorGreen { get; set; } = "#2BD94A";
    public string ColorYellow { get; set; } = "#FFD000";
    public string ColorRed { get; set; } = "#FF2A2A";

    // ---- look ----
    public string Font { get; set; } = "Bahnschrift SemiBold";
    public double SizePct { get; set; } = 28;        // digit height, % of frame height
    public string Position { get; set; } = "center"; // center | bottom | top | bottomright | bottomleft | topright | topleft
    public string Shadow { get; set; } = "off";      // off | shadow | glow  (for overlaying on pictures)
    public string ShadowColor { get; set; } = "#000000";
    public double ShadowSize { get; set; } = 50;     // 0–100

    // ---- output ----
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int FrameRateN { get; set; } = 30000;
    public int FrameRateD { get; set; } = 1001;
    public int RemotePort { get; set; } = 9093;      // PPT+ 9090, Prompt+ 9091

    // the output and remote threads read Clocks: always replace the list, never change it in place
    public ClockConfig? Find(string kind) => Clocks.FirstOrDefault(x => x.Kind == kind);

    /// <summary>The timer a "countup" or "totime" command means: the original one, or else the first of that mode.</summary>
    public ClockConfig? First(string mode) =>
        Clocks.Where(c => c.Mode == mode).OrderBy(c => c.Kind is ClockKind.ToTime or ClockKind.CountUp ? 0 : 1).FirstOrDefault();

    public ClockConfig AddTimer(string mode, string name)
    {
        string unique = name;
        for (int i = 2; Clocks.Any(c => c.Display.Equals(unique, StringComparison.OrdinalIgnoreCase) || c.NdiName.Equals("Timer+ " + unique, StringComparison.OrdinalIgnoreCase)); i++) unique = $"{name} {i}";
        var t = new ClockConfig { Kind = "t" + Guid.NewGuid().ToString("N")[..6], Mode = mode, Name = unique, NdiName = "Timer+ " + unique, Enabled = true, Color = ColorNormal };
        Clocks = Clocks.Append(t).ToList();
        return t;
    }

    public void Remove(string kind) => Clocks = Clocks.Where(c => c.Kind != kind || !c.Custom).ToList();

    /// <summary>The fixed clocks first, then the added timers; converts settings from before timers could be added.</summary>
    public void Tidy()
    {
        var list = ClockKind.Fixed.Select(k => Find(k) ?? new ClockConfig { Kind = k, Enabled = k == ClockKind.Timer, NdiName = "Timer+ " + ClockKind.Title(k) }).ToList();
        if (!HasCustomTimers)
        {
            bool colour = ToTimeColorChange ?? ColorChange;
            var down = Find(ClockKind.ToTime) ?? new ClockConfig { Kind = ClockKind.ToTime, NdiName = "Timer+ Countdown to time" };
            (down.Mode, down.Name, down.Target, down.ColorChange, down.Color) = (TimerMode.ToTime, "Countdown to time", TargetTime, colour, ToTimeColorChange == null ? ColorNormal : ToTimeColor);
            var up = Find(ClockKind.CountUp) ?? new ClockConfig { Kind = ClockKind.CountUp, NdiName = "Timer+ Count up" };
            (up.Mode, up.Name, up.Seconds, up.ColorChange, up.Color) = (TimerMode.Up, "Count up", 0, false, ColorNormal);
            foreach (var c in new[] { down, up }) (c.WarnAtMin, c.DangerAtMin) = (WarnAtMin, DangerAtMin);
            list.Add(down); list.Add(up);
            HasCustomTimers = true;
        }
        else list.AddRange(Clocks.Where(c => c.Custom && !ClockKind.Fixed.Contains(c.Kind)).DistinctBy(c => c.Kind));
        Clocks = list;
    }

    public double[] PresetMinutes()
    {
        var list = new List<double>();
        foreach (var part in Presets.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0 && m < 24 * 60)
                list.Add(m);
        return list.Count > 0 ? list.ToArray() : new double[] { 1, 3, 5, 10, 15, 30, 60 };
    }

    public static string? OverridePath;
    static string FilePath => OverridePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TimerPlus", "settings.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static Settings Load()
    {
        Settings s;
        try { s = File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch { s = new(); }
        s.Tidy();
        s.SizePct = Math.Clamp(s.SizePct, 5, 90);
        s.ShadowSize = Math.Clamp(s.ShadowSize, 0, 100);
        if (s.Width < 320 || s.Height < 180) { s.Width = 1920; s.Height = 1080; }
        if (s.FrameRateN <= 0 || s.FrameRateD <= 0) { s.FrameRateN = 30000; s.FrameRateD = 1001; }
        return s;
    }

    public void Save()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts)); } catch { }
    }

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this))!;
}
