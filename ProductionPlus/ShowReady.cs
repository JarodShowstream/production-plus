using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace ProductionPlus;

/// <summary>
/// "Show ready": turns off what interrupts or slows a show PC, for this PC only. Every change first records the old
/// value in a snapshot file, so Undo puts each one back. Only steps that apply to this PC are offered (an app that
/// isn't running, a graphics card that isn't there, isn't listed). Admin steps run in one elevated copy of this exe.
/// </summary>
public static class ShowReady
{
    /// <summary>One thing Show ready can do. Default: ticked when the dialog opens.</summary>
    public sealed record Step(string Id, string Group, string Title, string Note, bool Admin, bool Default = true);

    /// <summary>Old values, keyed by what was changed; a null value means "wasn't there", so Undo deletes it.</summary>
    public sealed class Snapshot
    {
        public DateTime At { get; set; } = DateTime.Now;
        public Dictionary<string, string?> Old { get; set; } = new();
        public List<string> Closed { get; set; } = new();          // full paths of apps that were closed, to start again
        public List<string> Done { get; set; } = new();            // step ids applied
        public List<string> Failed { get; set; } = new();          // "title: reason"
    }

    public static string SnapPath => Path.Combine(Suite.DataDir, "showready.json");
    public static Snapshot? Saved() { try { return File.Exists(SnapPath) ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(SnapPath)) : null; } catch { return null; } }
    static void Save(Snapshot s) => File.WriteAllText(SnapPath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));

    // registry root for the HKCU steps; tests point it at a scratch key
    internal static RegistryKey User = Registry.CurrentUser;

    // ===================================================================== what this PC has
    /// <summary>Apps that are safe to close during a show, by process name. Never vMix, Zoom, PowerPoint, Companion or the suite.</summary>
    static readonly (string name, string[] procs)[] Background =
    {
        ("Steam", new[] { "steam", "steamwebhelper" }), ("Discord", new[] { "Discord" }), ("Spotify", new[] { "Spotify" }),
        ("Epic Games", new[] { "EpicGamesLauncher", "EpicWebHelper" }), ("Battle.net", new[] { "Battle.net" }), ("EA app", new[] { "EADesktop", "EABackgroundService" }),
        ("Ubisoft Connect", new[] { "upc", "UplayWebCore" }), ("GOG Galaxy", new[] { "GalaxyClient" }), ("Overwolf", new[] { "Overwolf" }), ("Medal", new[] { "Medal" }),
        ("OneDrive", new[] { "OneDrive" }), ("Dropbox", new[] { "Dropbox" }), ("Google Drive", new[] { "GoogleDriveFS" }), ("iCloud", new[] { "iCloudDrive", "iCloudServices" }),
        ("Teams", new[] { "ms-teams", "Teams" }), ("Slack", new[] { "slack" }), ("WhatsApp", new[] { "WhatsApp" }), ("Telegram", new[] { "Telegram" }),
        ("Adobe Creative Cloud", new[] { "Creative Cloud", "CCXProcess", "Adobe Desktop Service", "AdobeIPCBroker", "CCLibrary" }),
        ("NVIDIA overlay", new[] { "NVIDIA Share" }), ("Razer Synapse", new[] { "RazerAppEngine" }), ("Logitech G HUB", new[] { "lghub", "lghub_agent" }),
    };

    static string[] GpuNames()
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            return cls?.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit))
                .Select(n => cls.OpenSubKey(n)?.GetValue("DriverDesc") as string).OfType<string>().Distinct().ToArray() ?? Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Programs to put on the strong graphics card, as found on this PC.</summary>
    public static List<string> GpuApps()
    {
        var list = new List<string>();
        void Add(string? p) { if (!string.IsNullOrEmpty(p) && File.Exists(p) && !list.Contains(p, StringComparer.OrdinalIgnoreCase)) list.Add(p); }
        foreach (var n in new[] { "vMix64", "vMix", "POWERPNT", "Zoom" })
            foreach (var p in Process.GetProcessesByName(n)) { try { Add(p.MainModule?.FileName); } catch { } p.Dispose(); }
        Add(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\powerpnt.exe", "", null) as string);
        foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (Directory.Exists(pf)) foreach (var d in Directory.GetDirectories(pf, "vMix*")) Add(Path.Combine(d, "vMix64.exe"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Zoom", "bin", "Zoom.exe"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zoom", "bin", "Zoom.exe"));
        foreach (var a in Suite.Apps) Add(a.Path);
        return list;
    }

    static bool WiredUp() => System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Any(n =>
        n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet
        && !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) && !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
        && n.GetIPProperties().GatewayAddresses.Count > 0);

    static string? WifiName() => System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
        n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211)?.Name;

    /// <summary>Every step that applies to this PC right now.</summary>
    public static List<Step> Detect()
    {
        var s = new List<Step>
        {
            new("power", "Power", "Best performance power mode", "High performance plan, or the Best performance mode on laptops that only have Balanced.", false),
            new("nosleep", "Power", "Never sleep, hibernate or turn off the screen", "On battery and plugged in. Also stops Windows cutting power to idle USB devices (clickers, audio interfaces).", false),
            new("screensaver", "Power", "Screen saver off", "", false),
            new("dnd", "Interruptions", "Do Not Disturb: no Windows notifications", "Pop-ups would show on screen and on any screen capture.", false),
            new("update", "Interruptions", "Pause Windows Update for 7 days", "No restarts or big downloads during the show. Undo resumes it.", true),
            new("gamebar", "Interruptions", "Game Bar and background game recording off", "", false),
            new("ducking", "Audio", "Don't turn other sounds down during calls", "Otherwise Windows lowers your program audio whenever Zoom or Teams is on a call.", false),
        };
        var gpus = GpuNames();
        if (gpus.Length >= 2 && gpus.Any(g => g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || g.Contains("Radeon", StringComparison.OrdinalIgnoreCase)))
            s.Add(new("gpu", "Display", "Use the " + (gpus.FirstOrDefault(g => g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) ?? "strong graphics card") + " for show apps",
                string.Join(", ", GpuApps().Select(Path.GetFileNameWithoutExtension).Distinct()) + ". Takes effect the next time each app starts.", false));
        if (Process.GetProcessesByName("vMix64").Length + Process.GetProcessesByName("vMix").Length > 0)
            s.Add(new("vmixprio", "Apps", "vMix at high priority", "Until vMix restarts.", false));
        s.Add(new("lowprio", "Apps", "Production+ and Sentry+ windows at low priority", "PowerPoint, vMix and Zoom come first. The feeds (PPT+ and the others) keep normal priority.", false));
        s.Add(new("autorestart", "Apps", "Restart Production+ apps if one crashes", "PPT+, Timer+ and the others come back by themselves, with the same NDI names.", false));
        foreach (var (name, procs) in Background)
            if (procs.Any(Running))
                s.Add(new("close:" + name, "Close background apps", name, "Undo starts it again.", false));
        if (WiredUp() && WifiName() is string wifi)
            s.Add(new("wifi", "Network", $"Wi-Fi off (this PC is wired)", "Stops NDI and Zoom picking the slower link. Leave unticked if you control this PC over Wi-Fi.", true, Default: false));
        s.Add(new("time", "Network", "Set the clock from the internet now", "So the recorder's start times are exact.", true));
        return s;
    }

    /// <summary>Settings this can't change safely from outside: shown as a list to check by hand.</summary>
    public static readonly string[] ByHand =
    {
        "Zoom: Settings > Audio > untick \"Automatically adjust microphone volume\"; turn on Original sound for musicians if needed.",
        "Zoom: Settings > General > untick automatic updates.",
        "PowerPoint: AutoSave off for the show deck; File > Options > General > untick Designer suggestions.",
        "vMix: Settings > Performance, check the recording drive has space for the whole show.",
    };

    // ===================================================================== apply and undo
    /// <summary>Apply the ticked steps. Admin steps go to one elevated copy of this exe (one Windows prompt). Returns the snapshot.</summary>
    public static Snapshot Apply(IReadOnlyCollection<string> ids, Func<bool>? elevate = null)
    {
        var snap = Saved() ?? new Snapshot();
        var steps = Detect().Where(x => ids.Contains(x.Id)).ToList();
        foreach (var st in steps.Where(x => !x.Admin)) Run(st, snap, apply: true);
        Save(snap);
        var admin = steps.Where(x => x.Admin).Select(x => x.Id).ToList();
        if (admin.Count > 0)
        {
            if (!(elevate ?? (() => RunElevated("apply", admin)))()) { snap.Failed.AddRange(admin.Select(a => $"{steps.First(x => x.Id == a).Title}: Windows didn't give admin permission")); Save(snap); }
            snap = Saved() ?? snap;
        }
        return snap;
    }

    /// <summary>Put everything back from the snapshot, then forget it.</summary>
    public static List<string> Undo(Func<bool>? elevate = null)
    {
        var snap = Saved(); if (snap == null) return new();
        var problems = new List<string>();
        UndoUser(snap, problems);
        Save(snap);
        if (snap.Old.Keys.Any(IsAdminKey) && !(elevate ?? (() => RunElevated("undo", new())))()) problems.Add("Windows Update, Wi-Fi and the other admin settings: Windows didn't give admin permission, so they stay as they are.");
        else { try { File.Delete(SnapPath); } catch { } }
        return problems;
    }

    static bool IsAdminKey(string k) => k.StartsWith("HKLM\\") || k.StartsWith("wifi:");

    /// <summary>The elevated half: --showready-admin apply id,id | undo.</summary>
    public static int AdminMain(string verb, string ids)
    {
        var snap = Saved() ?? new Snapshot();
        if (verb == "apply")
            foreach (var st in Detect().Where(x => x.Admin && ids.Split(',').Contains(x.Id))) Run(st, snap, apply: true);
        else
        {
            foreach (var k in snap.Old.Keys.Where(IsAdminKey).ToList())
            {
                try { Restore(k, snap.Old[k]); snap.Old.Remove(k); } catch (Exception ex) { snap.Failed.Add($"{k}: {ex.Message}"); }
            }
        }
        Save(snap);
        return 0;
    }

    static bool RunElevated(string verb, List<string> ids)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--showready-admin {verb} {string.Join(",", ids)}".Trim())
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit(60_000);
            return p != null && p.HasExited && p.ExitCode == 0;
        }
        catch { return false; }   // the user said no to the Windows prompt
    }

    static void Run(Step st, Snapshot snap, bool apply)
    {
        try
        {
            switch (st.Id)
            {
                case "power": Power(snap); break;
                case "nosleep":
                    foreach (var (sub, set) in new[] { ("SUB_SLEEP", "STANDBYIDLE"), ("SUB_SLEEP", "HIBERNATEIDLE"), ("SUB_VIDEO", "VIDEOIDLE"),
                                                         ("2a737441-1930-4402-8d77-b2bebba308a3", "48e6b7a6-50f5-4782-a5d4-53bb8f07e226") })   // USB selective suspend
                        foreach (var ac in new[] { true, false }) PowerValue(snap, sub, set, ac, 0);
                    PowerCfg("/setactive SCHEME_CURRENT");
                    break;
                case "screensaver": SetUser(snap, @"Control Panel\Desktop", "ScreenSaveActive", "0"); SystemParametersInfo(0x0011, 0, IntPtr.Zero, 2); break;   // SPI_SETSCREENSAVEACTIVE off
                case "dnd": SetUser(snap, @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings", "NOC_GLOBAL_SETTING_TOASTS_ENABLED", 0); break;
                case "gamebar":
                    SetUser(snap, @"System\GameConfigStore", "GameDVR_Enabled", 0);
                    SetUser(snap, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
                    break;
                case "ducking": SetUser(snap, @"Software\Microsoft\Multimedia\Audio", "UserDuckingPreference", 3); break;   // 3 = do nothing
                case "gpu": foreach (var exe in GpuApps()) SetUser(snap, @"Software\Microsoft\DirectX\UserGpuPreferences", exe, "GpuPreference=2;"); break;
                case "vmixprio": foreach (var n in new[] { "vMix64", "vMix" }) foreach (var p in Process.GetProcessesByName(n)) using (p) p.PriorityClass = ProcessPriorityClass.High; break;
                case "lowprio":
                    foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Environment.ProcessPath!)))
                        using (p) try { if (!IsAgent(p)) p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    break;
                case "autorestart": AutoRestart(snap); break;
                case "update": PauseUpdates(snap); break;
                case "wifi":
                    if (WifiName() is string w) { snap.Old["wifi:" + w] = "on"; Netsh($"interface set interface name=\"{w}\" admin=disabled"); }
                    break;
                case "time": SyncClock(); break;
                default:
                    if (st.Id.StartsWith("close:")) CloseApp(st.Id[6..], snap);
                    break;
            }
            snap.Done.Add(st.Id);
        }
        catch (Exception ex) { snap.Failed.Add($"{st.Title}: {ex.Message}"); }
    }

    // ---- registry, recorded first
    static string UserKey(string path, string name) => $"HKCU\\{path}|{name}";

    internal static void SetUser(Snapshot snap, string path, string name, object value)
    {
        string k = UserKey(path, name);
        using var key = User.CreateSubKey(path, true);
        if (!snap.Old.ContainsKey(k)) snap.Old[k] = Encode(key.GetValue(name), key.GetValueNames().Contains(name) ? key.GetValueKind(name) : RegistryValueKind.Unknown);
        key.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
    }

    static string? Encode(object? v, RegistryValueKind kind) => v == null ? null : kind == RegistryValueKind.DWord ? "dword:" + v : "sz:" + v;

    static void Restore(string k, string? old)
    {
        if (k.StartsWith("wifi:")) { Netsh($"interface set interface name=\"{k[5..]}\" admin=enabled"); return; }
        if (k.StartsWith("power:")) { var p = k.Split(':'); PowerCfg($"/set{p[3]}valueindex SCHEME_CURRENT {p[1]} {p[2]} {old}"); PowerCfg("/setactive SCHEME_CURRENT"); return; }
        if (k == "scheme") { PowerCfg("/setactive " + old); return; }
        if (k == "overlay") { if (Guid.TryParse(old, out var g)) PowerSetActiveOverlayScheme(g); return; }
        if (k.StartsWith("autorestart:")) { AgentPost($"autorestart?app={k[12..]}&on={(old == "1" ? 1 : 0)}"); return; }
        var bar = k.IndexOf('|'); string hivePath = k[..bar], name = k[(bar + 1)..];
        var root = hivePath.StartsWith("HKLM\\") ? Registry.LocalMachine : User;
        using var key = root.CreateSubKey(hivePath[5..], true);
        if (old == null) key.DeleteValue(name, false);
        else if (old.StartsWith("dword:")) key.SetValue(name, int.Parse(old[6..]), RegistryValueKind.DWord);
        else key.SetValue(name, old[3..], RegistryValueKind.String);
        if (name == "ScreenSaveActive" && User == Registry.CurrentUser) SystemParametersInfo(0x0011, old == "sz:1" ? 1u : 0u, IntPtr.Zero, 2);
    }

    static void UndoUser(Snapshot snap, List<string> problems)
    {
        // the power scheme goes back before its values, so the values land on the right scheme
        foreach (var k in snap.Old.Keys.Where(k => !IsAdminKey(k)).OrderBy(k => k == "scheme" ? 0 : k == "overlay" ? 1 : 2).ToList())
        {
            try { Restore(k, snap.Old[k]); snap.Old.Remove(k); }
            catch (Exception ex) { problems.Add($"{k}: {ex.Message}"); }
        }
        foreach (var exe in snap.Closed)
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose(); }
            catch (Exception ex) { problems.Add($"Couldn't start {Path.GetFileNameWithoutExtension(exe)} again: {ex.Message}"); }
        snap.Closed.Clear();
        foreach (var n in new[] { "vMix64", "vMix" }) foreach (var p in Process.GetProcessesByName(n)) using (p) try { p.PriorityClass = ProcessPriorityClass.Normal; } catch { }
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Environment.ProcessPath!))) using (p) try { p.PriorityClass = ProcessPriorityClass.Normal; } catch { }
        snap.Done.Clear(); snap.Failed.Clear();
    }

    // ---- power
    [DllImport("powrprof.dll")] static extern uint PowerGetEffectiveOverlayScheme(out Guid g);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveOverlayScheme(Guid g);
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, IntPtr pv, uint winIni);
    static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");
    const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", Ultimate = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    static void Power(Snapshot snap)
    {
        string active = System.Text.RegularExpressions.Regex.Match(PowerCfg("/getactivescheme"), "[0-9a-f]{8}-[0-9a-f-]{27}").Value;
        string list = PowerCfg("/list");
        string? target = list.Contains(Ultimate) ? Ultimate : list.Contains(HighPerformance) ? HighPerformance : null;
        if (target != null)
        {
            if (!snap.Old.ContainsKey("scheme")) snap.Old["scheme"] = active;
            if (!active.Equals(target, StringComparison.OrdinalIgnoreCase)) PowerCfg("/setactive " + target);
            // also the Settings app's Power mode box, which is separate from the plan
            if (PowerGetEffectiveOverlayScheme(out var was) == 0 && PowerSetActiveOverlayScheme(BestPerformance) == 0 && !snap.Old.ContainsKey("overlay"))
                snap.Old["overlay"] = was.ToString();
            return;
        }
        // Modern Standby laptops only have Balanced: use its Best performance mode (the Settings slider) instead
        if (PowerGetEffectiveOverlayScheme(out var cur) != 0) throw new InvalidOperationException("this PC has no performance plan or mode to switch to");
        if (!snap.Old.ContainsKey("overlay")) snap.Old["overlay"] = cur.ToString();
        if (PowerSetActiveOverlayScheme(BestPerformance) != 0) throw new InvalidOperationException("Windows refused the Best performance mode");
    }

    static void PowerValue(Snapshot snap, string sub, string set, bool ac, int value)
    {
        string k = $"power:{sub}:{set}:{(ac ? "ac" : "dc")}";
        if (!snap.Old.ContainsKey(k))
        {
            var m = System.Text.RegularExpressions.Regex.Match(PowerCfg($"/q SCHEME_CURRENT {sub} {set}"), (ac ? "AC" : "DC") + @"[^\n]*?:\s*0x([0-9a-fA-F]+)");
            if (!m.Success) return;   // this PC doesn't have that setting (e.g. no hibernate): nothing to change
            snap.Old[k] = Convert.ToInt64(m.Groups[1].Value, 16).ToString();
        }
        PowerCfg($"/set{(ac ? "ac" : "dc")}valueindex SCHEME_CURRENT {sub} {set} {value}");
    }

    static string PowerCfg(string args) => Exec("powercfg", args);
    static string Netsh(string args) => Exec("netsh", args);

    static string Exec(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        if (p.ExitCode != 0) throw new InvalidOperationException(o.Trim().Split('\n').FirstOrDefault()?.Trim() ?? $"{exe} failed");
        return o;
    }

    // ---- Windows Update: the same values the Settings app's "Pause for 1 week" writes
    static void PauseUpdates(Snapshot snap)
    {
        const string path = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
        using var key = Registry.LocalMachine.CreateSubKey(path, true);
        string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), until = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-ddTHH:mm:ssZ");
        foreach (var (name, v) in new[] { ("PauseUpdatesStartTime", now), ("PauseUpdatesExpiryTime", until), ("PauseFeatureUpdatesStartTime", now), ("PauseFeatureUpdatesEndTime", until),
                                          ("PauseQualityUpdatesStartTime", now), ("PauseQualityUpdatesEndTime", until) })
        {
            string k = $"HKLM\\{path}|{name}";
            if (!snap.Old.ContainsKey(k)) snap.Old[k] = Encode(key.GetValue(name), key.GetValueNames().Contains(name) ? key.GetValueKind(name) : RegistryValueKind.Unknown);
            key.SetValue(name, v, RegistryValueKind.String);
        }
    }

    // ---- apps
    static bool IsAgent(Process p) { try { return p.MainWindowHandle == IntPtr.Zero; } catch { return true; } }

    static bool Running(string proc) { var ps = Process.GetProcessesByName(proc); foreach (var p in ps) p.Dispose(); return ps.Length > 0; }

    /// <summary>Close an app and its helpers: politely first, then end it. Its main exe is remembered so Undo can start it again.</summary>
    static void CloseApp(string name, Snapshot snap)
    {
        var procs = Background.First(b => b.name == name).procs;
        bool first = true;
        foreach (var proc in procs)
        {
            foreach (var p in Process.GetProcessesByName(proc))
                using (p)
                {
                    string? path = null; try { path = p.MainModule?.FileName; } catch { }
                    if (first && path != null && !snap.Closed.Contains(path, StringComparer.OrdinalIgnoreCase)) snap.Closed.Add(path);
                    try { if (!p.CloseMainWindow() || !p.WaitForExit(4000)) { p.Kill(entireProcessTree: true); p.WaitForExit(3000); } } catch { }
                }
            first = false;
        }
    }

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    static string AgentPost(string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{Agent.Port}/api/agent/{path}");
        req.Headers.Add("X-ProdPlus", "1");   // the agent refuses POSTs without it
        return Http.Send(req).EnsureSuccessStatusCode().Content.ReadAsStringAsync().GetAwaiter().GetResult();
    }

    // Windows Time stops itself when idle on PCs not on a domain; resync fails with 0x80070426 until it runs
    static void SyncClock()
    {
        try { Exec("net", "start w32time"); } catch { }   // fails if already running
        try { Exec("w32tm", "/resync /force"); }
        catch { Thread.Sleep(2000); Exec("w32tm", "/resync /force"); }   // a just-started service may not have a time source yet
    }

    static void AutoRestart(Snapshot snap)
    {
        using var d = JsonDocument.Parse(Http.GetStringAsync($"http://127.0.0.1:{Agent.Port}/api/agent").GetAwaiter().GetResult());
        foreach (var a in d.RootElement.GetProperty("apps").EnumerateArray())
        {
            if (!a.GetProperty("installed").GetBoolean()) continue;
            string id = a.GetProperty("id").GetString()!;
            if (!snap.Old.ContainsKey("autorestart:" + id)) snap.Old["autorestart:" + id] = a.GetProperty("autoRestart").GetBoolean() ? "1" : "0";
            AgentPost($"autorestart?app={id}&on=1");
        }
    }

    /// <summary>For tests: what Apply would do here, without doing it.</summary>
    public static string DryRun()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var s in Detect()) sb.AppendLine($"[{(s.Default ? "x" : " ")}] {s.Group} / {s.Title}{(s.Admin ? "  (admin)" : "")}  {s.Note}");
        sb.AppendLine("GPUs: " + string.Join(" | ", GpuNames()));
        sb.AppendLine("GPU apps: " + string.Join(" | ", GpuApps()));
        sb.AppendLine("active scheme: " + PowerCfg("/getactivescheme").Trim());
        sb.AppendLine("overlay api: " + (PowerGetEffectiveOverlayScheme(out var g) == 0 ? g.ToString() : "none"));
        foreach (var (sub, set) in new[] { ("SUB_SLEEP", "STANDBYIDLE"), ("SUB_VIDEO", "VIDEOIDLE"), ("SUB_SLEEP", "HIBERNATEIDLE"), ("2a737441-1930-4402-8d77-b2bebba308a3", "48e6b7a6-50f5-4782-a5d4-53bb8f07e226") })
        {
            var q = PowerCfg($"/q SCHEME_CURRENT {sub} {set}");
            var ac = System.Text.RegularExpressions.Regex.Match(q, @"AC[^\n]*?:\s*0x([0-9a-fA-F]+)"); var dc = System.Text.RegularExpressions.Regex.Match(q, @"DC[^\n]*?:\s*0x([0-9a-fA-F]+)");
            sb.AppendLine($"{set}: ac {(ac.Success ? ac.Groups[1].Value : "-")} dc {(dc.Success ? dc.Groups[1].Value : "-")}");
        }
        return sb.ToString();
    }
}
