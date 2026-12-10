using System.Text.Json;

namespace PptNdi;

public sealed class Settings
{
    public bool SlideEnabled { get; set; } = true;
    public bool NextEnabled { get; set; } = true;
    public bool NotesEnabled { get; set; } = true;
    public string SlideName { get; set; } = "PPT Slide";
    public string NextName { get; set; } = "PPT Next";
    public string NotesName { get; set; } = "PPT Notes";

    public string SlideFps { get; set; } = "30";
    /// <summary>Bumped when a default changes, so saved settings that still hold the old default move to the new one.</summary>
    public int DefaultsVersion { get; set; } = 1;
    public string StaticFps { get; set; } = "30";
    public int OutputWidth { get; set; } = 1920;
    public int OutputHeight { get; set; } = 1080;

    public bool AudioEnabled { get; set; } = true;
    public string AudioDeviceId { get; set; } = ""; // "" = default output

    public string NotesFont { get; set; } = "Segoe UI";
    public double NotesFontSize { get; set; } = 64;
    public string NotesTextColor { get; set; } = "#FFFFFF";
    public string NotesBackColor { get; set; } = "#000000";
    public double NotesMargin { get; set; } = 80;
    public double NotesLineSpacing { get; set; } = 1.25;
    public bool NotesHeader { get; set; } = true;
    public bool NotesScrollbar { get; set; } = true;
    public bool NotesResetOnSlide { get; set; } = true;

    public bool PrompterEnabled { get; set; } = true;
    public string PrompterName { get; set; } = "PPT Teleprompter";
    public bool PrompterFlipH { get; set; } = true;
    public bool PrompterFlipV { get; set; } = false;
    public double PrompterSideMargin { get; set; } = 240;
    public string PrompterTextColor { get; set; } = "#FFFFFF";
    public string PrompterBackColor { get; set; } = "#000000";

    // Presenter view: one 1920x1080 feed with the current slide, the next slide and the notes, boxes placed in the editor
    public bool PresenterEnabled { get; set; } = true;
    public string PresenterName { get; set; } = "PPT Presenter";
    public double[] PresenterCurrent { get; set; } = { 40, 120, 1180, 664 };   // x, y, width, height in 1920x1080 pixels
    public double[] PresenterNext { get; set; } = { 1260, 120, 620, 349 };
    public double[] PresenterNotes { get; set; } = { 1260, 540, 620, 500 };
    public double PresenterNotesSize { get; set; } = 34;

    public int RemotePort { get; set; } = 9090;

    // Voice follow: scroll notes/prompter at the speaker's pace
    public bool VoiceFollowEnabled { get; set; } = false;
    public string VoiceSource { get; set; } = "";       // "ndi:<source name>" or "dev:<capture device id>"
    public double VoiceSensitivity { get; set; } = 10;  // dB above noise floor
    public double VoiceSpeedScale { get; set; } = 1.0;
    public string VoiceFollowMode { get; set; } = "words";  // "words" = speech recognition, "pace" = rhythm only
    public double VoiceMatchThreshold { get; set; } = 80;    // % of recent words that must match the script

    // Clicker (e.g. PerfectCue Micro on its normal keys): see Clicker.cs
    public bool ClickerEnabled { get; set; } = false;
    public string ClickerNext { get; set; } = "Right";
    public string ClickerBack { get; set; } = "Left";
    public bool ClickerVmix { get; set; } = false;
    public string ClickerVmixHost { get; set; } = "";
    public int ClickerVmixInput { get; set; } = 1;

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

    /// <summary>--settings-dir (tests): keeps a test copy away from the real settings.</summary>
    public static string? OverrideDir;
    public static string Dir => OverrideDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PptNdi");
    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<Settings>(json) ?? new();
                // files from before version 1 lack the field: 60 fps was the old default, 30 is the new one
                if (!json.Contains("\"DefaultsVersion\"") && s.SlideFps == "60") s.SlideFps = "30";
                return s;
            }
        }
        catch { }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this))!;
}
