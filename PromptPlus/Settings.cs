using System.Text.Json;

namespace PptNdi;

public sealed class Settings
{
    // ---- outputs (changing these restarts the feeds)
    public bool PrompterEnabled { get; set; } = true;
    public string PrompterName { get; set; } = "Prompt+ Prompter";
    public bool DsmEnabled { get; set; } = true;
    public string DsmName { get; set; } = "Prompt+ DSM";
    public int OutputWidth { get; set; } = 1920;
    public int OutputHeight { get; set; } = 1080;
    public string Fps { get; set; } = "59.94";
    public int RemotePort { get; set; } = 9091;   // PPT+ uses 9090, so both can run together

    // ---- look (shared by both feeds so they show identical line breaks)
    public string Font { get; set; } = "Segoe UI";
    public double FontSize { get; set; } = 72;          // px on the prompter feed
    public double LineSpacing { get; set; } = 1.3;
    public string TextColor { get; set; } = "#FFFFFF";
    public string BackColor { get; set; } = "#000000";
    public string HeadingColor { get; set; } = "#FFD60A";
    public string DirectionColor { get; set; } = "#7FD1FF";
    public double ReadingLine { get; set; } = 0.3;      // fraction of the picture height
    public bool ReadingMarker { get; set; } = true;
    public string MarkerColor { get; set; } = "#FFD60A";
    public double Speed { get; set; } = 90;             // px/s on the prompter feed
    // QPrompt-style speed steps: ↑↓ and the wheel move one step; speed = StepBase × step^1.15 (px/s at 1080 lines)
    public int StartStep { get; set; } = 3;
    public double StepBase { get; set; } = 25;
    public bool OpenInPromptMode { get; set; } = true;  // open straight into the prompter view, like QPrompt
    public bool ShadeReadingRegion { get; set; }        // dim the text above and below the reading line in prompt mode

    // ---- prompter feed
    public bool PrompterFlipH { get; set; } = true;
    public bool PrompterFlipV { get; set; } = false;
    public double PrompterSideMargin { get; set; } = 260;

    // ---- DSM feed (full width, scaled so its lines match the prompter)
    public double DsmMargin { get; set; } = 60;
    public bool DsmInfoBar { get; set; } = true;
    public double DsmTextScale { get; set; } = 1.3;     // DSM text size relative to the prompter's

    // ---- voice follow
    public bool VoiceFollowEnabled { get; set; } = false;
    public string VoiceSource { get; set; } = "";
    public double VoiceSensitivity { get; set; } = 10;
    public double VoiceSpeedScale { get; set; } = 1.0;
    public string VoiceFollowMode { get; set; } = "words";
    public double VoiceMatchThreshold { get; set; } = 80;

    // ---- editor
    public string LastScriptPath { get; set; } = "";
    public bool EditorFollows { get; set; } = true;

    public static (int n, int d) ParseFps(string s) => s switch
    {
        "59.94" => (60000, 1001),
        "29.97" => (30000, 1001),
        "50" => (50, 1),
        "30" => (30, 1),
        "25" => (25, 1),
        "24" => (24, 1),
        _ => (60, 1),
    };
    public static readonly string[] FpsOptions = { "24", "25", "29.97", "30", "50", "59.94", "60" };
    public static readonly string[] ResOptions = { "1280x720", "1920x1080", "3840x2160" };

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PromptPlus");
    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this))!;
}
