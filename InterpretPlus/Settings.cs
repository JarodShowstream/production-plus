using System.Text.Json;

namespace InterpretPlus;

public sealed class Settings
{
    public string Engine { get; set; } = "local";          // local | cloud
    public string InputKind { get; set; } = "file";        // file | device
    public string InputFile { get; set; } = "";
    public bool LoopFile { get; set; }
    public string InputDevice { get; set; } = "";
    public string OutEn { get; set; } = "";                // output device ids ("" = default)
    public string OutFr { get; set; } = "";
    public string OutSolo { get; set; } = "";
    public bool SoloSplit { get; set; }                     // L = floor, R = soloed channel
    public double LookaheadSec { get; set; } = 1.5;         // passthrough delay so the language switch lands on time
    public double DuckUnderVoice { get; set; } = 0.35;      // passthrough level while a translation is speaking
    public string Glossary { get; set; } = "Showstream = Showstream\nPHIL = PHIL";
    public string PackDir { get; set; } = "";
    public string HelperUrl { get; set; } = Helper.DefaultUrl;  // sign-in helper (WordPress plugin or AWS Lambda)
    public List<RecentMeeting> RecentMeetings { get; set; } = new();
    public string LastPreset { get; set; } = "";               // "" = %LOCALAPPDATA%\InterpretPlus\pack, else the dev pack

    public static string? OverrideDir;
    public static string Dir => OverrideDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "InterpretPlus");
    static string FilePath => Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };
    public static Settings Load() { try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new() : new(); } catch { return new(); } }
    public void Save() { try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts)); } catch { } }

    public Dictionary<string, string> GlossaryMap()
    {
        var d = new Dictionary<string, string>();
        foreach (var line in Glossary.Split('\n'))
        {
            var i = line.IndexOf('=');
            if (i <= 0) continue;
            var k = line[..i].Trim(); var v = line[(i + 1)..].Trim();
            if (k.Length > 0) d[k] = v.Length > 0 ? v : k;
        }
        return d;
    }
}
