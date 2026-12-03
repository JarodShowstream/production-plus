using System.Text.Json;

namespace CamPlus;

public sealed class CamConfig
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class Settings
{
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public int FrameRateN { get; set; } = 30000;
    public int FrameRateD { get; set; } = 1001;
    public string Style { get; set; } = "brand";   // brand | light
    public int CamCount { get; set; } = 6;
    public List<CamConfig> Cams { get; set; } = new();

    public bool TestEnabled { get; set; } = true;
    public string TestName { get; set; } = "TEST SIGNAL";
    public string TestPattern { get; set; } = "phil";    // phil (dance loop with music) | smpte | ramp | black
    public string TestMotion { get; set; } = "low";      // low = 1 frame/s | full = every frame
    public bool ToneEnabled { get; set; } = true;
    public double ToneFreq { get; set; } = 1000;
    public double ToneLevelDb { get; set; } = -20;
    public bool ToneIdent { get; set; } = true;   // EBU-style: left channel blips off every 3 s

    public const int MaxCams = 12;

    public CamConfig Cam(int i)
    {
        while (Cams.Count <= i) Cams.Add(new CamConfig { Name = $"CAM {Cams.Count + 1}", Label = (Cams.Count + 1).ToString() });
        return Cams[i];
    }

    public static string? OverridePath;
    static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static string FilePath => OverridePath ?? Path.Combine(AppData, "PlaceholderPlus", "settings.json");
    static string OldCamPlusPath => Path.Combine(AppData, "CamPlus", "settings.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static Settings Load()
    {
        Settings s;
        try
        {
            if (File.Exists(FilePath)) s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
            else if (OverridePath == null && File.Exists(OldCamPlusPath))
            {
                // carry cameras/names over from CAM+, but move to the low-bandwidth defaults
                s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(OldCamPlusPath)) ?? new();
                s.Width = 1280; s.Height = 720; s.TestMotion = "low"; s.Style = "brand";
            }
            else s = new();
        }
        catch { s = new(); }
        for (int i = 0; i < MaxCams; i++) s.Cam(i);
        s.CamCount = Math.Clamp(s.CamCount, 1, MaxCams);
        if (s.Style != "light") s.Style = "brand";
        return s;
    }

    public void Save()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts)); } catch { }
    }
}
