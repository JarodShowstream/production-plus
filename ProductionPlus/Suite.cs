using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ProductionPlus;

/// <summary>One app of the suite. The launcher cards, the agent and Sentry+ all use this list.</summary>
public sealed record AppInfo(string Id, string Name, string Exe, string Logo, string Accent, string Tagline, string Detail,
    string SettingsFolder, int RemotePort = 0, bool Wip = false, bool Optional = false)
{
    /// <summary>Optional apps (for other software) aren't in the install: the launcher downloads them into their own folder,
    /// which a Production+ update leaves alone (it clears the install folder).</summary>
    public string Path => Optional ? System.IO.Path.Combine(Suite.AppsDir, Id, Exe) : System.IO.Path.Combine(AppContext.BaseDirectory, Exe);

    /// <summary>The port of the app's web remote (0 = it has none); follows a port changed in the app's own settings.</summary>
    public int CurrentPort()
    {
        if (RemotePort == 0) return 0;
        try
        {
            var f = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SettingsFolder, "settings.json");
            if (File.Exists(f))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(f));
                if (d.RootElement.TryGetProperty("RemotePort", out var p) && p.TryGetInt32(out int n) && n is > 0 and < 65536) return n;
            }
        }
        catch { }
        return RemotePort;
    }

    /// <summary>The running copy, or null. The caller disposes it.</summary>
    public Process? Running()
    {
        Process? hit = null;
        foreach (var p in Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(Exe)))
            if (hit == null) hit = p; else p.Dispose();
        return hit;
    }
}

public static class Suite
{
    public static readonly AppInfo[] Apps =
    {
        new("ppt", "PPT+", "PptNdi.exe", "pptplus_256.png", "#F2306F", "PowerPoint presenter view over NDI",
            "Current slide (with audio), next slide, speaker notes and a mirrored teleprompter feed, plus a web remote.", "PptNdi", 9090),
        new("placeholder", "Placeholder+", "PlaceholderPlus.exe", "placeholderplus_256.png", "#3B5BFF", "Camera placeholders & test signal",
            "CAM 1–12 stand-in feeds and colour bars with line-up tone, at almost no network bandwidth.", "PlaceholderPlus"),
        new("prompt", "Prompt+", "PromptPlus.exe", "promptplus_256.png", "#13B57A", "Script prompter with voice follow",
            "Write or import scripts, prompt with mirror and DSM feeds, and let offline Whisper follow the presenter.", "PromptPlus", 9091),
        new("timer", "Timer+", "TimerPlus.exe", "timerplus_256.png", "#FF8A1F", "NDI timers & clocks for overlays",
            "Countdown that runs into +over time, with transparent feeds, colour warnings and Companion control.", "TimerPlus", 9093),
        new("interpret", "Interpret+", "InterpretPlus.exe", "interpretplus_256.png", "#9B6BFF", "English ⇄ French interpretation",
            "Live EN/FR interpreter channels for Zoom: passthrough plus spoken translation, transcript and solo bus.", "InterpretPlus", Wip: true),
        new("captions", "Captions+", "CaptionsPlus.exe", "captionsplus_256.png", "#14B4E6", "Live captions over NDI",
            "Automatic, confirmed-word captions from your mixer: speaker names and colours, roll-up or pop-on, transparent feed.", "CaptionsPlus"),
        // ---- apps for other software: installed from the launcher by the PCs that need them
        new("cables", "Cables+", "CablesPlus.exe", "cablesplus_256.png", "#FF4E5B", "For VB-Audio virtual cables",
            "One sample rate for every cable, the right names and icons, and repairs when Windows mixes them up.", "CablesPlus", Optional: true),
        new("amaran", "Amaran+", "AmaranPlus.exe", "amaranplus_256.png", "#FFC94D", "For amaran lights",
            "Groups, blended presets and a master for amaran lights, from any browser or Companion. Uses the free amaran desktop app.", "AmaranPlus", 9095, Optional: true),
        new("ptz", "PTZ+", "PtzPlus.exe", "ptzplus_256.png", "#4FC3F7", "For PTZ cameras",
            "Match the colour of Canon, Fomako and BirdDog PTZ cameras to a reference camera, using their NDI pictures.", "PtzPlus", 9096, Optional: true),
    };

    /// <summary>Where optional apps are installed (per user, outside the install folder).</summary>
    public static string AppsDir => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetCommandLineArgs().Contains("--local") ? "ProductionPlus-test" : "ProductionPlus", "Apps");

    public static string DataDir
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetCommandLineArgs().Contains("--local") ? "ProductionPlus-test" : "ProductionPlus");
            Directory.CreateDirectory(d);
            return d;
        }
    }
}

// ---- what an agent reports (shared by the agent and Sentry+) ----
public sealed record FeedState(string Name, int Receivers, Showstream.Ndi.FeedHealth? Health = null);
public sealed record PptState(bool Running, bool InShow, string? File, int Slide, int Count);
public sealed record AppState(string Id, bool Installed, bool Running, int Pid, int? Receivers, List<FeedState>? Feeds, int RemotePort, bool AutoRestart, PptState? Ppt);
public sealed record LinkState(string Name, bool Wifi, long Mbps, double SendMbps, string Mac);
public sealed record Vitals(double Cpu, double RamUsedGb, double RamTotalGb, double? Gpu, double DiskFreeGb);
/// <summary>Kind: exit (closed on that PC), crash, restarted, gaveup; from the recorder (App "recorder"): alert, info.</summary>
public sealed record AgentEvent(long Seq, DateTime Time, string App, string Kind, string Text);
public sealed record AgentState(string Machine, string Version, string Boot, List<AppState> Apps, LinkState? Link, Vitals Vitals, List<AgentEvent> Events);
public sealed record Beacon(int ProdPlus, string Machine, int Port, string Version, string? Mac);
