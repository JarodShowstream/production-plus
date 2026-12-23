using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PtzPlus.Ndi;

namespace PtzPlus;

public sealed class CamConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Brand { get; set; } = "canon";   // canon | fomako | birddog
    public string Host { get; set; } = "";
    public int Port { get; set; }                  // 0 = the brand's usual port
    public string Ndi { get; set; } = "";          // full NDI source name, "MACHINE (NAME)"
}

public sealed class Settings
{
    public int RemotePort { get; set; } = 9096;    // only changeable here, in settings.json
    public int SettleMs { get; set; } = 1200;      // wait after each change before looking: NDI HX delay plus the camera's own white balance ramp
}

public sealed class Saved
{
    public List<CamConfig> Cameras { get; set; } = new();
    public string Reference { get; set; } = "";
    public double[] Box { get; set; } = { 0.2, 0.2, 0.8, 0.8 };   // the part of the picture that's compared
    public Settings Settings { get; set; } = new();
}

/// <summary>The cameras, their pictures, and matching. Thread-safe: the page, Companion and the matcher all call in.</summary>
public sealed class Rig : IDisposable
{
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PtzPlus");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    sealed class Live
    {
        public required ICamera Cam;
        public IPicture? Pic;   // opened only while someone is looking or matching: HX cameras allow few streams, and vMix needs them
        public string Ndi = "";
        public Dictionary<string, int> Values = new();
        public string? Error;
        public Look? Look;
        public DateTime ReadAt;
    }

    readonly string _file;
    readonly object _gate = new();
    readonly Dictionary<string, Live> _live = new();
    readonly Func<CamConfig, ICamera> _driver;
    readonly Func<string, IPicture?> _picture;
    public Saved S { get; }
    public event Action? Changed;

    // matching
    CancellationTokenSource? _matchCts;
    string _matchCam = "", _matchStep = "";
    readonly Dictionary<string, List<KnobResult>> _results = new();
    readonly Dictionary<string, List<string>> _leftover = new();
    Dictionary<string, (Dictionary<string, int> values, string? mode)>? _undo;
    /// <summary>How many control pages are open; feeds stay closed while it's 0 and nothing is matching.</summary>
    public Func<int> Viewers = () => 0;
    public TimeSpan IdleGrace = TimeSpan.FromSeconds(30);
    DateTime _wantedAt = DateTime.MinValue;
    List<string> _ndiSources = new();

    /// <param name="driver">and <paramref name="picture"/> are swapped for fakes by the self-test</param>
    public Rig(string? file = null, Func<CamConfig, ICamera>? driver = null, Func<string, IPicture?>? picture = null)
    {
        _file = file ?? Path.Combine(Dir, "settings.json");
        _driver = driver ?? Driver;
        _picture = picture ?? (s => string.IsNullOrEmpty(s) ? null : new NdiPicture(s));
        try { S = File.Exists(_file) ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) ?? new() : new(); } catch { S = new(); }
        foreach (var c in S.Cameras) Open(c);
    }

    public static ICamera Driver(CamConfig c) => c.Brand switch
    {
        "canon" => new CanonCamera(c.Host, c.Port),
        "birddog" => new ViscaCamera(c.Host, c.Port, udp: true),
        _ => new ViscaCamera(c.Host, c.Port, udp: false),
    };

    void Open(CamConfig c) => _live[c.Id] = new Live { Cam = _driver(c), Ndi = c.Ndi };

    /// <summary>Opens the NDI feeds while the page is open or a match runs; closes them once nobody has needed them for a while.</summary>
    public void Pictures()
    {
        bool want = Viewers() > 0 || _matchCts != null;
        var close = new List<IPicture>();
        lock (_gate)
        {
            if (want) _wantedAt = DateTime.UtcNow;
            bool idle = !want && DateTime.UtcNow - _wantedAt >= IdleGrace;
            foreach (var l in _live.Values)
                if (want && l.Pic == null && l.Ndi != "") l.Pic = _picture(l.Ndi);
                else if (idle && l.Pic != null) { close.Add(l.Pic); l.Pic = null; l.Look = null; }
        }
        foreach (var p in close) p.Dispose();   // outside the lock: an NDI receiver takes a moment to close
    }
    void Close(string id) { if (_live.Remove(id, out var l)) { l.Cam.Dispose(); l.Pic?.Dispose(); } }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        string json; lock (_gate) json = JsonSerializer.Serialize(S, Json);
        File.WriteAllText(_file + ".tmp", json);
        File.Move(_file + ".tmp", _file, true);
    }

    /// <summary>Keeps the page's numbers fresh: picture measures every second, camera settings every few seconds (not while matching).</summary>
    public void Start(CancellationToken ct, bool listNdi = true) => Task.Run(async () =>
    {
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            Pictures();
            if (listNdi && tick % 3 == 0) try { var l = NdiFinder.Sources(); lock (_gate) _ndiSources = l; } catch { }
            List<(string id, Live l)> cams; lock (_gate) cams = _live.Select(kv => (kv.Key, kv.Value)).ToList();
            foreach (var (id, l) in cams)
            {
                var f = l.Pic?.Latest();
                lock (_gate) l.Look = f == null ? null : Measure(f.Value.bgr, f.Value.w, f.Value.h);
                if (_matchCts != null || (DateTime.UtcNow - l.ReadAt).TotalSeconds < 5) continue;
                try { var v = await l.Cam.Read(); lock (_gate) { l.Values = v; l.Error = null; } }
                catch (Exception ex) { lock (_gate) l.Error = Plain(ex); }
                l.ReadAt = DateTime.UtcNow;
            }
            Changed?.Invoke();
            tick++;
            try { await Task.Delay(1000, ct); } catch { }
        }
    });

    Look Measure(byte[] bgr, int w, int h) { var b = S.Box; return Look.Measure(bgr, w, h, b[0], b[1], b[2], b[3]); }

    /// <summary>Waits for the picture to settle after a change, then averages the next few frames.</summary>
    async Task<Look> Settled(string id, CancellationToken ct, int frames = 5)
    {
        Live l; lock (_gate) l = _live[id];
        if (l.Pic == null) throw new InvalidOperationException("this camera has no NDI picture chosen");
        await Task.Delay(S.Settings.SettleMs, ct);
        var looks = new List<Look>();
        long seen = l.Pic.Count;
        var until = DateTime.UtcNow.AddSeconds(4);
        while (looks.Count < frames)
        {
            if (DateTime.UtcNow > until) throw new InvalidOperationException($"no picture is coming in from {S.Cameras.FirstOrDefault(x => x.Id == id)?.Name} over NDI");
            var f = l.Pic.Latest();
            if (f != null && f.Value.n > seen) { seen = f.Value.n; looks.Add(Measure(f.Value.bgr, f.Value.w, f.Value.h)); }
            else await Task.Delay(15, ct);
        }
        return Look.Average(looks);
    }

    public string? Picture(string id, out byte[]? bmp)
    {
        bmp = null;
        Live? l; lock (_gate) _live.TryGetValue(id, out l);
        var f = l?.Pic?.Latest();
        if (f == null) return "no picture";
        bmp = NdiPicture.Bmp(f.Value.bgr, f.Value.w, f.Value.h);
        return null;
    }

    // ---------- commands (page, Companion, HTTP) ----------

    /// <summary>Runs one command; returns an error to show, or null.</summary>
    public string? Do(JsonObject c)
    {
        string cmd = Str(c, "cmd");
        string id = Str(c, "id");
        try
        {
            switch (cmd)
            {
                case "addCamera":
                {
                    var cc = new CamConfig { Id = "c" + Guid.NewGuid().ToString("N")[..6] };
                    if (Fill(cc, c) is { } err) return err;
                    lock (_gate) { S.Cameras.Add(cc); Open(cc); if (S.Reference == "") S.Reference = cc.Id; }
                    break;
                }
                case "updateCamera":
                {
                    lock (_gate)
                    {
                        var cc = S.Cameras.FirstOrDefault(x => x.Id == id);
                        if (cc == null) return "no such camera";
                        if (Fill(cc, c) is { } err) return err;
                        Close(id); Open(cc);
                    }
                    break;
                }
                case "removeCamera":
                    lock (_gate)
                    {
                        if (S.Cameras.RemoveAll(x => x.Id == id) == 0) return "no such camera";
                        Close(id);
                        if (S.Reference == id) S.Reference = S.Cameras.FirstOrDefault()?.Id ?? "";
                    }
                    break;
                case "setReference":
                    lock (_gate) { if (!_live.ContainsKey(id)) return "no such camera"; S.Reference = id; }
                    break;
                case "set":
                {
                    Live? l; lock (_gate) _live.TryGetValue(id, out l);
                    var k = l?.Cam.Knobs.FirstOrDefault(x => x.Id == Str(c, "knob"));
                    if (l == null || k == null) return "no such camera or setting";
                    if (Num(c["value"]) is not double v) return "value must be a number";
                    int n = Math.Clamp((int)Math.Round(v), k.Min, k.Max);
                    l.Cam.Set(k, n).GetAwaiter().GetResult();
                    lock (_gate) l.Values[k.Id] = n;
                    break;
                }
                case "box":
                {
                    var b = new[] { "x0", "y0", "x1", "y1" }.Select(n => Num(c[n])).ToArray();
                    if (b.Any(x => x is not (>= 0 and <= 1)) || b[2] - b[0] < 0.05 || b[3] - b[1] < 0.05) return "the box must be inside the picture";
                    lock (_gate) S.Box = b.Select(x => x!.Value).ToArray();
                    break;
                }
                case "match": return StartMatch(id);
                case "stop": _matchCts?.Cancel(); break;
                case "undo": return Undo();
                case "settings":
                    if (Num(c["settleMs"]) is double ms) lock (_gate) S.Settings.SettleMs = Math.Clamp((int)ms, 300, 5000);
                    break;
                default: return $"unknown command '{cmd}'";
            }
        }
        catch (Exception ex) { return Plain(ex); }
        if (cmd != "set") Save();
        Changed?.Invoke();
        return null;
    }

    static string? Fill(CamConfig cc, JsonObject c)
    {
        if (c["name"] != null) cc.Name = Str(c, "name").Trim();
        if (c["brand"] != null) cc.Brand = Str(c, "brand");
        if (c["host"] != null) cc.Host = Str(c, "host").Trim();
        if (c["port"] != null) cc.Port = (int)(Num(c["port"]) ?? 0);
        if (c["ndi"] != null) cc.Ndi = Str(c, "ndi");
        if (cc.Brand is not ("canon" or "fomako" or "birddog")) return "brand must be canon, fomako or birddog";
        if (cc.Host == "") return "enter the camera's IP address";
        if (cc.Name == "") cc.Name = cc.Host;
        return null;
    }

    string? StartMatch(string only)
    {
        List<string> targets;
        lock (_gate)
        {
            if (_matchCts != null) return "already matching";
            if (!_live.ContainsKey(S.Reference)) return "choose a reference camera first";
            targets = only != "" ? new() { only } : S.Cameras.Select(x => x.Id).Where(x => x != S.Reference).ToList();
            if (targets.Contains(S.Reference)) return "that's the reference camera; it stays as it is";
            if (targets.Count == 0 || targets.Any(t => !_live.ContainsKey(t))) return "no camera to match";
            if (targets.Prepend(S.Reference).FirstOrDefault(t => _live[t].Ndi == "") is { } blind)
                return $"choose the NDI feed for {S.Cameras.First(x => x.Id == blind).Name} first (Edit), so PTZ+ can see its picture";
            _matchCts = new CancellationTokenSource();
            _undo = new();
            foreach (var t in targets) { _results.Remove(t); _leftover.Remove(t); }
        }
        var ct = _matchCts.Token;
        Pictures();
        _ = Task.Run(async () =>
        {
            string refId = S.Reference;
            try
            {
                Step(refId, "Looking at the reference");
                var target = await Settled(refId, ct, 8);
                foreach (var id in targets)
                {
                    Live l; lock (_gate) l = _live[id];
                    var mode = await l.Cam.Mode();
                    var before = await l.Cam.Read();
                    lock (_gate) _undo![id] = (before, mode);
                    using var one = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    one.CancelAfter(TimeSpan.FromMinutes(3));   // per camera, so "match all" with several cameras isn't cut short
                    List<KnobResult> r; Look final;
                    try { r = await new Matcher(l.Cam, t => Settled(id, t), s => Step(id, s)).Run(target, one.Token); final = await Settled(id, one.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { throw new TimeoutException($"{Name(id)} took longer than 3 minutes. Undo puts it back; try a longer wait after each change if its picture is slow."); }
                    lock (_gate) { _results[id] = r; _leftover[id] = Leftover(l.Cam, r, target, final); l.ReadAt = default; }
                    Changed?.Invoke();
                }
                Step("", "Done");
            }
            catch (OperationCanceledException) { Step("", "Stopped. Undo puts the cameras back."); }
            catch (Exception ex) { Step("", "Stopped: " + (ex is TimeoutException ? ex.Message : Plain(ex))); }
            finally { lock (_gate) { _matchCts?.Dispose(); _matchCts = null; } Changed?.Invoke(); }
        });
        return null;
    }

    string Name(string id) { lock (_gate) return S.Cameras.FirstOrDefault(x => x.Id == id)?.Name ?? id; }

    void Step(string cam, string text) { lock (_gate) { _matchCam = cam; _matchStep = text; } Changed?.Invoke(); }

    /// <summary>What still differs after matching, in plain words; says when the camera simply has no control for it.</summary>
    static List<string> Leftover(ICamera cam, List<KnobResult> results, Look target, Look now)
    {
        var l = new List<string>();
        foreach (var a in Matcher.Order)
        {
            double d = now.Of(a) - target.Of(a);
            if (Math.Abs(d) <= Look.Tolerance(a) * 1.5) continue;
            string what = a switch
            {
                "exposure" => $"{(d > 0 ? "brighter" : "darker")} by {Math.Abs(d) / Math.Max(1, target.Exposure):P0}",
                "contrast" => $"{(d > 0 ? "more" : "less")} contrast ({Math.Abs(d) / Math.Max(1, target.Contrast):P0})",
                "red" => $"{(d > 0 ? "more" : "less")} red ({Math.Abs(Math.Exp(d) - 1):P0})",
                "blue" => $"{(d > 0 ? "more" : "less")} blue ({Math.Abs(Math.Exp(d) - 1):P0})",
                _ => $"{(d > 0 ? "more" : "less")} saturated ({Math.Abs(d) / Math.Max(0.01, target.Saturation):P0})",
            };
            var why = results.FirstOrDefault(r => r.Affects == a && r.Note != "")?.Note;
            l.Add(!cam.Knobs.Any(k => k.Affects == a) ? $"Still {what}: this camera has no control for it." : why != null ? $"Still {what}: {why}." : $"Still {what}.");
        }
        return l;
    }

    string? Undo()
    {
        List<(string id, Dictionary<string, int> values, string? mode)> u;
        lock (_gate)
        {
            if (_matchCts != null) return "stop matching first";
            if (_undo == null || _undo.Count == 0) return "nothing to undo";
            u = _undo.Select(kv => (kv.Key, kv.Value.values, kv.Value.mode)).ToList();
        }
        var failed = new List<string>();
        foreach (var (id, values, mode) in u)
        {
            Live? l; lock (_gate) _live.TryGetValue(id, out l);
            if (l == null) { lock (_gate) _undo!.Remove(id); continue; }
            try
            {
                foreach (var k in l.Cam.Knobs) if (values.TryGetValue(k.Id, out int v)) l.Cam.Set(k, v).GetAwaiter().GetResult();
                if (mode != null) l.Cam.SetMode(mode).GetAwaiter().GetResult();   // last: some cameras refuse gains once back on auto
                lock (_gate) { _undo!.Remove(id); _results.Remove(id); _leftover.Remove(id); l.ReadAt = default; }
            }
            catch (Exception ex) { failed.Add($"{Name(id)} ({Plain(ex)})"); }
        }
        lock (_gate) if (_undo!.Count == 0) _undo = null;
        if (failed.Count > 0) return "couldn't put back " + string.Join(", ", failed) + ". Press Undo again when it answers.";
        Step("", "Undone");
        return null;
    }

    // ---------- state for the page and Companion ----------

    public string StateJson()
    {
        lock (_gate)
        {
            var cams = new JsonArray();
            foreach (var c in S.Cameras)
            {
                var l = _live[c.Id];
                var knobs = new JsonArray();
                foreach (var k in l.Cam.Knobs)
                    knobs.Add(new JsonObject { ["id"] = k.Id, ["label"] = k.Label, ["affects"] = k.Affects, ["min"] = k.Min, ["max"] = k.Max, ["step"] = k.Step,
                        ["value"] = l.Values.TryGetValue(k.Id, out int v) ? v : null });
                cams.Add(new JsonObject
                {
                    ["id"] = c.Id, ["name"] = c.Name, ["brand"] = c.Brand, ["host"] = c.Host, ["port"] = c.Port, ["ndi"] = c.Ndi,
                    ["reference"] = c.Id == S.Reference, ["error"] = l.Error, ["picture"] = l.Pic?.Live == true, ["pictureError"] = l.Pic?.Error,
                    ["look"] = l.Look == null ? null : JsonSerializer.SerializeToNode(l.Look),
                    ["knobs"] = knobs,
                    ["results"] = _results.TryGetValue(c.Id, out var r) ? JsonSerializer.SerializeToNode(r) : null,
                    ["leftover"] = _leftover.TryGetValue(c.Id, out var lo) ? JsonSerializer.SerializeToNode(lo) : null,
                });
            }
            return new JsonObject
            {
                ["cameras"] = cams, ["reference"] = S.Reference, ["box"] = JsonSerializer.SerializeToNode(S.Box),
                ["matching"] = _matchCts != null, ["matchCamera"] = _matchCam, ["matchStep"] = _matchStep, ["canUndo"] = _undo != null && _matchCts == null,
                ["ndiSources"] = JsonSerializer.SerializeToNode(_ndiSources), ["settings"] = JsonSerializer.SerializeToNode(S.Settings),
            }.ToJsonString();
        }
    }

    public (int Cameras, int Pictures, string Reference, string Step) Summary()
    {
        lock (_gate) return (S.Cameras.Count, _live.Values.Count(l => l.Pic?.Live == true), S.Cameras.FirstOrDefault(x => x.Id == S.Reference)?.Name ?? "", _matchStep);
    }

    static string Plain(Exception ex) => ex switch
    {
        TaskCanceledException or OperationCanceledException => "the camera didn't answer in time",
        System.Net.Http.HttpRequestException h => "couldn't reach the camera (" + h.Message + ")",
        System.Net.Sockets.SocketException s => "couldn't reach the camera (" + s.Message + ")",
        _ => ex.Message,
    };

    static string Str(JsonObject c, string k) => c[k] is JsonValue v ? v.ToString() : "";

    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out string? s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    public void Dispose() { _matchCts?.Cancel(); lock (_gate) foreach (var id in _live.Keys.ToList()) Close(id); }
}
