using System.Text.Json;

namespace TimerPlus;

/// <summary>The clocks Timer+ can send. Each one is its own NDI source, created only while it is switched on.</summary>
public static class ClockKind
{
    public const string Timer = "timer";          // the main countdown (vMix-style): counts to 0, then +00:01, +00:02 …
    public const string ToTime = "totime";        // countdown to a time of day, then counts up past it
    public const string TimeOfDay = "tod";
    public const string CountUp = "countup";      // stopwatch
    public const string Production = "production"; // board: time of day, timer and count-up together

    public static readonly string[] All = { Timer, ToTime, TimeOfDay, CountUp, Production };

    public static string Title(string kind) => kind switch
    {
        Timer => "Timer",
        ToTime => "Countdown to time",
        TimeOfDay => "Time of day",
        CountUp => "Count up",
        Production => "Production clock",
        _ => kind
    };
}

public sealed class ClockConfig
{
    public string Kind { get; set; } = ClockKind.Timer;
    public bool Enabled { get; set; }
    public string NdiName { get; set; } = "";
    public string Title { get; set; } = "";          // optional caption above the time
}

public sealed class Settings
{
    // ---- clocks ----
    public List<ClockConfig> Clocks { get; set; } = new();
    public string Presets { get; set; } = "1, 3, 5, 10, 15, 30, 60";   // minutes, for the preset buttons
    public double TimerSeconds { get; set; } = 300;                    // last programmed duration
    public string TargetTime { get; set; } = "19:30";                  // countdown-to-time target (24 h)
    public bool Use24h { get; set; }
    public bool TodSeconds { get; set; } = true;
    public string Format { get; set; } = "auto";                       // auto = MM:SS under an hour | hms = always H:MM:SS

    // ---- colours ----
    public bool ColorChange { get; set; } = true;
    public double WarnAtMin { get; set; } = 10;      // green until here …
    public double DangerAtMin { get; set; } = 5;     // … yellow until here, then red to 0
    public bool FlashOver { get; set; } = true;      // over time: flash red / yellow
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

    public ClockConfig Clock(string kind)
    {
        var c = Clocks.FirstOrDefault(x => x.Kind == kind);
        if (c == null)
        {
            c = new ClockConfig { Kind = kind, Enabled = kind == ClockKind.Timer, NdiName = "Timer+ " + ClockKind.Title(kind) };
            Clocks.Add(c);
        }
        return c;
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
        foreach (var k in ClockKind.All) s.Clock(k);
        s.Clocks = ClockKind.All.Select(k => s.Clock(k)).ToList();   // fixed order, no strays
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
