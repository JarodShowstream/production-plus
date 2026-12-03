using System.Text.Json;

namespace CaptionsPlus;

/// <summary>One person on a mixer channel (advanced inputs).</summary>
public sealed class Speaker
{
    public bool Enabled { get; set; } = true;
    public int Channel { get; set; } = 1;              // 1-based channel of the input device
    public string Label { get; set; } = "";
    public string Color { get; set; } = "#FFFFFF";
    public double GateDb { get; set; } = -42;          // level that counts as someone talking
}

public sealed class Settings
{
    // input
    public string Device { get; set; } = "";
    public bool Advanced { get; set; }
    public int SimpleChannel { get; set; }                       // 0 = mix of all channels
    public double SimpleGateDb { get; set; } = -42;
    public List<Speaker> Speakers { get; set; } = new()
    {
        new() { Channel = 1, Label = "HOST", Color = "#FFD60A" },
        new() { Channel = 2, Label = "GUEST", Color = "#5AC8FA" },
    };

    // engine
    public int Confirm { get; set; } = 1;            // 1 fastest … 3 most passes; 4 = only at the end of each phrase
    public bool Gpu { get; set; } = true;           // off = CPU only, if vMix needs the whole graphics card
    public int Threads { get; set; } = 3;
    public double PauseSec { get; set; } = 0.6;     // silence that ends a phrase

    // text
    public bool SoundTags { get; set; } = true;
    public bool Censor { get; set; } = true;
    public string CensorWords { get; set; } = "";       // extra words; the built-in list is always used and never shown
    public string Glossary { get; set; } = "Showstream = Showstream\nNDI = NDI\nvMix = vMix";

    // layout
    public string Mode { get; set; } = "rollup";     // rollup | popon
    public int Lines { get; set; } = 2;
    public int MaxChars { get; set; } = 42;
    public string Position { get; set; } = "bottom"; // bottom | top
    public double MarginPct { get; set; } = 7;      // safe area (of the frame height / width)
    public string Align { get; set; } = "center";    // left | center
    public double HoldSec { get; set; } = 6;        // captions clear after this long with nothing new

    // text look
    public string Font { get; set; } = "Segoe UI";
    public double FontSize { get; set; } = 52;
    public bool Bold { get; set; } = true;
    public string TextColor { get; set; } = "#FFFFFF";
    public bool ShowLabels { get; set; } = true;
    public bool ColorText { get; set; }                       // whole line in the speaker's colour (else just the label)
    public double OutlineWidth { get; set; } = 0;
    public string OutlineColor { get; set; } = "#000000";

    // shadow
    public bool Shadow { get; set; } = true;
    public string ShadowColor { get; set; } = "#000000";
    public double ShadowOffset { get; set; } = 3;
    public double ShadowSoft { get; set; } = 6;
    public double ShadowOpacity { get; set; } = 0.85;

    // caption box
    public string Box { get; set; } = "block";       // none | block | lines
    public string BoxColor { get; set; } = "#000000";
    public double BoxOpacity { get; set; } = 0.7;
    public double BoxRadius { get; set; } = 10;
    public double BoxPadding { get; set; } = 18;
    public bool BoxFullWidth { get; set; }

    // output
    public string NdiName { get; set; } = "Captions+";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 30;

    public static string? OverrideDir;
    public static string Dir => OverrideDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CaptionsPlus");
    static string FilePath => Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };
    public static Settings Load()
    {
        Settings s;
        try { s = File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new() : new(); } catch { s = new(); }
        if (s.CensorWords.Trim() == TextRules.DefaultCensor) s.CensorWords = "";     // older versions stored the built-in list here
        return s;
    }
    public void Save() { try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts)); } catch { } }
    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this))!;
}
