using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmaranPlus;

public sealed class Light
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";         // ours; empty = the amaran app's name
    public string DeviceName { get; set; } = "";
    public bool Enabled { get; set; } = true;       // false = hidden and never sent to
    public double Level { get; set; } = 100;        // 0–100
    public double Cct { get; set; } = 5600;
    public int CctMin { get; set; } = 2700;
    public int CctMax { get; set; } = 6500;
    [System.Text.Json.Serialization.JsonIgnore] public bool Present;   // the amaran app lists it now
    public string Shown => Name.Length > 0 ? Name : DeviceName.Length > 0 ? DeviceName : Id;
}
public sealed class Group { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public List<string> Ids { get; set; } = new(); }
public sealed class Look { public double Level { get; set; } public double Cct { get; set; } }
public sealed class Preset
{
    public string Id { get; set; } = ""; public string Name { get; set; } = "";
    public Dictionary<string, Look> Looks { get; set; } = new();
    public double? Blend { get; set; }              // seconds; null = the default
}
public sealed class Settings
{
    public string AmaranUrl { get; set; } = AmaranLink.DefaultUrl;
    public int GapMs { get; set; } = 40;
    public bool SleepAtZero { get; set; } = true;
    public double DefaultBlend { get; set; } = 2;
    public int RemotePort { get; set; } = 9095;      // only changeable here, in settings.json
}
public sealed class Saved
{
    public Settings Settings { get; set; } = new();
    public List<Light> Lights { get; set; } = new();
    public List<Group> Groups { get; set; } = new();
    public List<Preset> Presets { get; set; } = new();
    public double Master { get; set; } = 100;
    public bool Blackout { get; set; }
    public double PreBlackout { get; set; } = 100;
}

/// <summary>
/// The rig: our lights, groups, presets and master, the fades, and the sender that keeps every light moving together.
/// One lock guards all state; the fade loop and the sender run on their own threads.
/// </summary>
public sealed class Rig
{
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AmaranPlus");
    readonly string _file;
    readonly object _gate = new();
    public readonly Saved S;
    public readonly AmaranLink Link = new();
    public event Action? Changed;

    // a fade per light (key = id) and one for the master ("" key)
    sealed class Fade { public double L0, L1, C0, C1, T0, Dur; }
    readonly Dictionary<string, Fade> _fades = new();
    Fade? _masterFade;
    // what each light was last sent: intensity 0–1000, cct, asleep
    sealed class Sent { public int I = -1, C = -1; public bool? Asleep; }
    readonly Dictionary<string, Sent> _sent = new();
    readonly SemaphoreSlim _inflight = new(3, 3);
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static double Now => Clock.Elapsed.TotalSeconds;
    public int Sends;   // messages sent (self-test)

    public Rig(string? file = null)
    {
        _file = file ?? Path.Combine(Dir, "settings.json");
        try { S = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) ?? new(); } catch { S = new(); }
        Link.Url = S.Settings.AmaranUrl;
        Link.ConnectionChanged += () => { if (Link.Connected) _ = RefreshDevices(); else Changed?.Invoke(); };
    }

    public void Save() { lock (_gate) { Directory.CreateDirectory(Path.GetDirectoryName(_file)!); File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(S, new JsonSerializerOptions { WriteIndented = true })); File.Move(_file + ".tmp", _file, true); } }

    public void Start(CancellationToken ct)
    {
        _ = Task.Run(() => Link.RunAsync(ct));
        new Thread(() => FadeLoop(ct)) { IsBackground = true, Name = "fades" }.Start();
        new Thread(() => SendLoop(ct)) { IsBackground = true, Name = "sender" }.Start();
    }

    // ---------- targets ----------
    /// <summary>light:ID, group:ID (or a name), all.</summary>
    List<Light> Targets(string? target)
    {
        target ??= "all";
        if (target == "all") return S.Lights.Where(l => l.Enabled).ToList();
        var (kind, key) = target.Split(':', 2) is [var k, var v] ? (k, v) : ("light", target);
        if (kind == "group")
        {
            var g = FindGroup(key);
            return g == null ? new() : S.Lights.Where(l => l.Enabled && g.Ids.Contains(l.Id)).ToList();
        }
        return S.Lights.Where(l => l.Enabled && (l.Id == key || l.Shown.Equals(key, StringComparison.OrdinalIgnoreCase))).Take(1).ToList();
    }
    Group? FindGroup(string key) => S.Groups.FirstOrDefault(g => g.Id == key) ?? S.Groups.FirstOrDefault(g => g.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
    Preset? FindPreset(string? key) => key == null ? null : S.Presets.FirstOrDefault(p => p.Id == key) ?? S.Presets.FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
    static string NewId(string prefix) => prefix + Guid.NewGuid().ToString("N")[..6];

    // ---------- fades ----------
    static double Ease(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);   // ease-in-out

    /// <summary>Move a light to level/cct over <paramref name="secs"/>; starts from wherever it is now, so nothing jumps.</summary>
    void FadeLight(Light l, double? level, double? cct, double secs)
    {
        double L1 = Math.Clamp(level ?? (_fades.TryGetValue(l.Id, out var f0) ? f0.L1 : l.Level), 0, 100);
        double C1 = Math.Clamp(cct ?? (_fades.TryGetValue(l.Id, out var f1) ? f1.C1 : l.Cct), l.CctMin, l.CctMax);
        if (secs <= 0) { _fades.Remove(l.Id); l.Level = L1; l.Cct = C1; return; }
        _fades[l.Id] = new Fade { L0 = l.Level, L1 = L1, C0 = l.Cct, C1 = C1, T0 = Now, Dur = secs };
    }
    void FadeMaster(double to, double secs)
    {
        to = Math.Clamp(to, 0, 100);
        if (secs <= 0) { _masterFade = null; S.Master = to; return; }
        _masterFade = new Fade { L0 = S.Master, L1 = to, T0 = Now, Dur = secs };
    }

    void FadeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Thread.Sleep(25);
            bool moved = false;
            lock (_gate)
            {
                double now = Now;
                foreach (var (id, f) in _fades.ToList())
                {
                    var l = S.Lights.FirstOrDefault(x => x.Id == id);
                    if (l == null) { _fades.Remove(id); continue; }
                    double k = Ease((now - f.T0) / f.Dur);
                    l.Level = f.L0 + (f.L1 - f.L0) * k; l.Cct = f.C0 + (f.C1 - f.C0) * k;
                    if (k >= 1) _fades.Remove(id);
                    moved = true;
                }
                if (_masterFade is { } m)
                {
                    double k = Ease((now - m.T0) / m.Dur);
                    S.Master = m.L0 + (m.L1 - m.L0) * k;
                    if (k >= 1) _masterFade = null;
                    moved = true;
                }
            }
            if (moved) Changed?.Invoke();
        }
    }

    // ---------- the sender ----------
    /// <summary>What a light should be sent now: intensity on amaran's 0–1000 scale and its clamped colour temperature.</summary>
    (int I, int C) Output(Light l) => ((int)Math.Round(l.Level * S.Master / 100 * 10), (int)Math.Round(Math.Clamp(l.Cct, l.CctMin, l.CctMax)));

    /// <summary>Round-robin over the lights: one message per light whose output changed, with a gap between messages.
    /// Only the newest value is ever sent, so fader moves never queue up.</summary>
    void SendLoop(CancellationToken ct)
    {
        int next = 0;
        while (!ct.IsCancellationRequested)
        {
            Func<Task>? job = null;
            lock (_gate)
            {
                var lights = S.Lights.Where(l => l.Enabled && l.Present).ToList();
                for (int n = 0; n < lights.Count && job == null; n++)
                {
                    var l = lights[(next + n) % lights.Count];
                    if (!_sent.TryGetValue(l.Id, out var s)) _sent[l.Id] = s = new Sent();
                    var (i, c) = Output(l);
                    bool sleep = S.Settings.SleepAtZero && i == 0;
                    string id = l.Id; bool daylight = l.CctMin == l.CctMax;
                    if (sleep) { if (s.Asleep != true) { s.Asleep = true; s.I = 0; job = () => Link.SetSleep(id, true); } }
                    else if (s.Asleep != false && S.Settings.SleepAtZero) { s.Asleep = false; job = () => Link.SetSleep(id, false); }   // wake before raising it
                    else if (i != s.I || (!daylight && c != s.C)) { s.I = i; s.C = c; job = daylight ? () => Link.SetIntensity(id, i) : () => Link.SetCct(id, c, i); }
                    if (job != null) next = (next + n + 1) % lights.Count;
                }
            }
            if (job == null || !Link.Connected) { Thread.Sleep(10); continue; }
            _inflight.Wait(ct);                 // at most 3 waiting for a reply; a reply that never comes is done after 1 s
            Interlocked.Increment(ref Sends);
            _ = job().ContinueWith(_ => _inflight.Release());
            Thread.Sleep(Math.Max(1, S.Settings.GapMs));
        }
    }

    /// <summary>Forget what was sent, so every light gets its current look again (after a reconnect).</summary>
    void Resend() { lock (_gate) _sent.Clear(); }

    // ---------- devices ----------
    public async Task RefreshDevices()
    {
        var list = await Link.Devices();
        var ranges = new Dictionary<string, (int, int)?>();
        foreach (var d in list) ranges[d.Id] = await Link.CctRange(d.Id);
        lock (_gate)
        {
            foreach (var l in S.Lights) l.Present = false;
            foreach (var d in list)
            {
                var l = S.Lights.FirstOrDefault(x => x.Id == d.Id);
                if (l == null) S.Lights.Add(l = new Light { Id = d.Id, Enabled = false });   // new lights wait to be added
                l.DeviceName = d.Name; l.Present = true;
                if (ranges[d.Id] is var (lo, hi)) { l.CctMin = lo; l.CctMax = hi; l.Cct = Math.Clamp(l.Cct, lo, hi); }
            }
        }
        Resend(); Save(); Changed?.Invoke();
    }

    // ---------- commands (the page, Companion and POST /api/cmd all come here) ----------
    // numbers arrive as JSON from the page, as query strings from GET /api/cmd, and as C# ints from code
    static double? Num(JsonNode? n) => n is not JsonValue v ? null : v.TryGetValue<double>(out var d) ? d : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<long>(out var l) ? l
        : v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) ? d : null;
    static bool? Bool(JsonNode? n) => n is not JsonValue v ? null : v.TryGetValue<bool>(out var b) ? b : (Str(n) ?? "").ToLowerInvariant() switch { "true" or "on" or "1" => true, "false" or "off" or "0" => false, _ => null };
    static string? Str(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;

    /// <summary>Runs one command; returns null when done, or why it couldn't.</summary>
    public string? Do(JsonObject c)
    {
        string cmd = Str(c["cmd"]) ?? "";
        string? target = Str(c["target"]);
        double? value = Num(c["value"]), fade = Num(c["fade"]), delta = Num(c["delta"]);
        bool save = true;
        lock (_gate)
        {
            switch (cmd)
            {
                case "setLevel": case "nudgeLevel": case "setCct": case "nudgeCct":
                {
                    var ls = Targets(target);
                    if (ls.Count == 0) return "no such light or group: " + target;
                    bool lvl = cmd.EndsWith("Level");
                    foreach (var l in ls)
                    {
                        double cur = lvl ? (_fades.TryGetValue(l.Id, out var f) ? f.L1 : l.Level) : (_fades.TryGetValue(l.Id, out var g) ? g.C1 : l.Cct);
                        double to = cmd.StartsWith("nudge") ? cur + (delta ?? value ?? 0) : value ?? cur;
                        FadeLight(l, lvl ? to : null, lvl ? null : to, fade ?? 0);
                    }
                    save = false;
                    break;
                }
                case "setMaster": FadeMaster(value ?? S.Master, fade ?? 0); S.Blackout = false; save = false; break;
                case "nudgeMaster": FadeMaster((_masterFade?.L1 ?? S.Master) + (delta ?? value ?? 0), fade ?? 0); S.Blackout = false; save = false; break;
                case "blackout":
                {
                    var mode = Str(c["mode"]) ?? Str(c["value"]) ?? "toggle";
                    bool on = mode switch { "on" or "true" => true, "off" or "false" => false, _ => !S.Blackout };
                    if (on == S.Blackout) break;
                    if (on) { S.PreBlackout = _masterFade?.L1 ?? S.Master; FadeMaster(0, fade ?? 0); }
                    else FadeMaster(S.PreBlackout, fade ?? 0);
                    S.Blackout = on;
                    break;
                }
                case "recallPreset":
                {
                    var p = FindPreset(Str(c["id"]) ?? target);
                    if (p == null) return "no such preset";
                    double secs = fade ?? p.Blend ?? S.Settings.DefaultBlend;   // the command's time, then the preset's, then the default
                    foreach (var (id, look) in p.Looks)
                        if (S.Lights.FirstOrDefault(l => l.Id == id && l.Enabled) is { } l) FadeLight(l, look.Level, look.Cct, secs);
                    save = false;
                    break;
                }
                case "savePreset":
                {
                    var ls = Targets(target);
                    if (ls.Count == 0) return "no lights to save";
                    var p = new Preset { Id = NewId("p"), Name = Str(c["name"]) ?? $"Preset {S.Presets.Count + 1}", Blend = Num(c["blend"]) };
                    foreach (var l in ls) p.Looks[l.Id] = Capture(l);
                    S.Presets.Add(p);
                    break;
                }
                case "updatePreset":
                {
                    var p = FindPreset(Str(c["id"]) ?? target);
                    if (p == null) return "no such preset";
                    foreach (var id in p.Looks.Keys.ToList()) if (S.Lights.FirstOrDefault(l => l.Id == id) is { } l) p.Looks[id] = Capture(l);
                    break;
                }
                case "renamePreset": { var p = FindPreset(Str(c["id"])); if (p == null) return "no such preset"; p.Name = Str(c["name"]) ?? p.Name; break; }
                case "presetBlend": { var p = FindPreset(Str(c["id"])); if (p == null) return "no such preset"; p.Blend = value is >= 0 ? value : null; break; }
                case "deletePreset": { var p = FindPreset(Str(c["id"])); if (p == null) return "no such preset"; S.Presets.Remove(p); break; }
                case "createGroup":
                    S.Groups.Add(new Group { Id = NewId("g"), Name = Str(c["name"]) ?? $"Group {S.Groups.Count + 1}", Ids = Ids(c["ids"]) ?? new() });
                    break;
                case "updateGroup":
                {
                    var g = FindGroup(Str(c["id"]) ?? "");
                    if (g == null) return "no such group";
                    g.Name = Str(c["name"]) ?? g.Name; g.Ids = Ids(c["ids"]) ?? g.Ids;
                    break;
                }
                case "deleteGroup": { var g = FindGroup(Str(c["id"]) ?? ""); if (g == null) return "no such group"; S.Groups.Remove(g); break; }
                case "renameLight": { var l = S.Lights.FirstOrDefault(x => x.Id == Str(c["id"])); if (l == null) return "no such light"; l.Name = (Str(c["name"]) ?? "").Trim(); break; }
                case "setLightEnabled":
                {
                    var l = S.Lights.FirstOrDefault(x => x.Id == Str(c["id"]));
                    if (l == null) return "no such light";
                    l.Enabled = Bool(c["on"]) ?? !l.Enabled;
                    _sent.Remove(l.Id);
                    break;
                }
                case "identify": { var l = S.Lights.FirstOrDefault(x => x.Id == Str(c["id"])); if (l == null) return "no such light"; _ = Identify(l); save = false; break; }
                case "refreshDevices": _ = RefreshDevices(); save = false; break;
                case "settings":
                {
                    var st = S.Settings;
                    if (Str(c["amaranUrl"]) is { Length: > 0 } u) { st.AmaranUrl = u.Trim(); Link.Url = st.AmaranUrl; }
                    if (Num(c["gapMs"]) is { } gap) st.GapMs = (int)Math.Clamp(gap, 5, 1000);
                    if (Bool(c["sleepAtZero"]) is { } zb) { st.SleepAtZero = zb; _sent.Clear(); }
                    if (Num(c["defaultBlend"]) is { } db) st.DefaultBlend = Math.Clamp(db, 0, 600);
                    break;
                }
                default: return "unknown command: " + cmd;
            }
        }
        if (save) Save();
        Changed?.Invoke();
        return null;
    }

    static List<string>? Ids(JsonNode? n) => n is JsonArray a ? a.Select(x => Str(x)).Where(x => x != null).Select(x => x!).Distinct().ToList() : null;
    // a light mid-fade is captured at where it is heading
    Look Capture(Light l) => _fades.TryGetValue(l.Id, out var f) ? new Look { Level = f.L1, Cct = f.C1 } : new Look { Level = l.Level, Cct = l.Cct };

    /// <summary>Blink a light (100% → 10% → 100%) through the normal sender, then put it back.</summary>
    async Task Identify(Light l)
    {
        double lvl, cct; lock (_gate) { var c = Capture(l); lvl = c.Level; cct = c.Cct; }
        double master = S.Master == 0 ? 1 : S.Master;
        foreach (var step in new[] { 100.0, 10, 100, 10, 100 })
        {
            lock (_gate) { _fades.Remove(l.Id); l.Level = Math.Min(100, step * 100 / master); }
            Changed?.Invoke();
            await Task.Delay(400);
        }
        lock (_gate) FadeLight(l, lvl, cct, 0);
        Changed?.Invoke();
    }

    /// <summary>For the window: lights added, more found in the amaran app, groups, presets, master, blackout.</summary>
    public (int Added, int Waiting, int Groups, int Presets, double Master, bool Blackout) Summary()
    {
        lock (_gate) return (S.Lights.Count(l => l.Enabled), S.Lights.Count(l => !l.Enabled && l.Present), S.Groups.Count, S.Presets.Count, S.Master, S.Blackout);
    }

    // ---------- state for the page and Companion ----------
    public string StateJson()
    {
        lock (_gate)
        {
            var on = S.Lights.Where(l => l.Enabled).ToList();
            object Avg(IEnumerable<Light> ls) { var x = ls.ToList(); return x.Count == 0 ? new { level = 0.0, cct = 0.0 } : new { level = Math.Round(x.Average(l => l.Level), 1), cct = Math.Round(x.Average(l => l.Cct)) }; }
            return JsonSerializer.Serialize(new
            {
                connected = Link.Connected, amaranUrl = Link.ConnectedUrl,
                master = Math.Round(S.Master, 1), blackout = S.Blackout,
                lights = S.Lights.Select(l => new { id = l.Id, name = l.Shown, deviceName = l.DeviceName, enabled = l.Enabled, present = l.Present, level = Math.Round(l.Level, 1), cct = Math.Round(l.Cct), cctMin = l.CctMin, cctMax = l.CctMax }),
                groups = S.Groups.Select(g => new { id = g.Id, name = g.Name, ids = g.Ids, look = Avg(on.Where(l => g.Ids.Contains(l.Id))) }),
                presets = S.Presets.Select(p => new { id = p.Id, name = p.Name, blend = p.Blend, active = Active(p) }),
                activePreset = S.Presets.FirstOrDefault(Active)?.Name ?? "",
                settings = S.Settings,
            }, JsonSerializerOptions.Web);
        }
    }

    // a preset is active when every light it covers is (within a small tolerance) where the preset puts it
    bool Active(Preset p) => p.Looks.Count > 0 && p.Looks.All(kv => S.Lights.FirstOrDefault(l => l.Id == kv.Key) is not { } l || !l.Enabled
        || (Math.Abs(l.Level - kv.Value.Level) < 1 && (l.CctMin == l.CctMax || Math.Abs(l.Cct - kv.Value.Cct) < 50)));
}
