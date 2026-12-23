using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PtzPlus.Ndi;

namespace PtzPlus;

/// <summary>
/// PtzPlus.exe --selftest out.txt: everything on 127.0.0.1, no NDI and no real cameras.
///  1. the drivers against fake cameras that log what they receive (Canon HTTP, VISCA over TCP, VISCA over UDP);
///  2. matching end to end through the Rig, with simulated cameras whose pictures react to their settings
///     (non-linear, a little noise, and a delay before a change shows), each brand starting with its own colour bias.
/// </summary>
public static class SelfTest
{
    static readonly StringBuilder Log = new();
    static int _fails;
    static void Check(string name, bool ok, string detail = "") { Log.AppendLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail != "" ? "  — " + detail : "")}"); if (!ok) _fails++; }

    public static async Task<(int, string)> Run()
    {
        try { Pictures(); } catch (Exception ex) { Check("pictures", false, ex.ToString()); }
        try { await Drivers(); } catch (Exception ex) { Check("drivers", false, ex.ToString()); }
        try { await Matching(); } catch (Exception ex) { Check("matching", false, ex.ToString()); }
        Log.AppendLine(_fails == 0 ? "ALL PASS" : $"{_fails} FAILED");
        return (_fails == 0 ? 0 : 1, Log.ToString());
    }

    /// <summary>A 1920x1080 BGRX frame, left half red and right half blue (with a padded stride), shrinks to the same picture.</summary>
    static unsafe void Pictures()
    {
        int w = 1920, h = 1080, stride = w * 4 + 64;
        var src = new byte[stride * h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++) { int i = y * stride + x * 4; if (x < w / 2) src[i + 2] = 200; else src[i] = 180; src[i + 1] = 40; }
        byte[] small;
        fixed (byte* p = src) small = NdiPicture.Shrink(p, w, h, stride, 144);
        int L(int x, int y, int c) => small[(y * NdiPicture.W + x) * 3 + c];
        Check("NDI frame shrinks to 256 wide with the right colours", small.Length == NdiPicture.W * 144 * 3 && L(10, 70, 2) == 200 && L(10, 70, 0) == 0 && L(240, 70, 0) == 180 && L(240, 70, 2) == 0 && L(10, 70, 1) == 40);
        var bmp = NdiPicture.Bmp(small, NdiPicture.W, 144);
        Check("preview .bmp is well formed", bmp[0] == 'B' && bmp[1] == 'M' && BitConverter.ToInt32(bmp, 2) == bmp.Length && BitConverter.ToInt32(bmp, 18) == NdiPicture.W);
    }

    // ---------- 1. drivers ----------

    static async Task Drivers()
    {
        Check("VISCA value reply", ViscaCamera.ParseValue(new byte[] { 0x90, 0x50, 0, 0, 0x0C, 0x08, 0xFF }) == 200 && ViscaCamera.ParseValue(new byte[] { 0x90, 0x50, 0, 0, 0, 0x09, 0xFF }) == 9);

        // Canon: a fake XC web server
        var canon = new Dictionary<string, string> { ["c.1.wb"] = "auto", ["c.1.wb.shift.rgain"] = "0", ["c.1.wb.shift.bgain"] = "0", ["c.1.ae.brightness"] = "0", ["c.1.blacklevel"] = "0" };
        var sent = new List<string>();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0"); b.Logging.ClearProviders();
        var app = b.Build();
        app.MapGet("/-wvhttp-01-/info.cgi", () => string.Join("\n", canon.Select(kv => $"{kv.Key}:={kv.Value}")));
        app.MapGet("/-wvhttp-01-/control.cgi", (HttpContext ctx) => { foreach (var q in ctx.Request.Query) { canon[q.Key] = q.Value.ToString(); lock (sent) sent.Add($"{q.Key}={q.Value}"); } return "OK"; });
        await app.StartAsync();
        int port = new Uri(app.Urls.First()).Port;
        using (var c = new CanonCamera("127.0.0.1", port))
        {
            await c.Prepare();
            Check("Canon: auto white balance is locked to kelvin", canon["c.1.wb"] == "kelvin", string.Join(" ", sent));
            await c.Set(c.Knobs.First(k => k.Affects == "red"), 12);
            var v = await c.Read();
            Check("Canon: set and read back red", v["c.1.wb.shift.rgain"] == 12 && sent.Contains("c.1.wb.shift.rgain=12"), string.Join(" ", sent));
            canon["c.1.wb"] = "daylight"; sent.Clear(); await c.Prepare();
            Check("Canon: a fixed white balance the user chose is left alone", sent.Count == 0);
        }
        await app.StopAsync();

        // VISCA over TCP (Fomako) and UDP with the Sony header (BirdDog)
        foreach (bool udp in new[] { false, true })
        {
            var regs = new Dictionary<byte, int> { [0x43] = 128, [0x44] = 128, [0x49] = 7, [0x4E] = 7, [0xA2] = 7 };
            var got = new List<string>();
            using var stop = new CancellationTokenSource();
            int p = udp ? FakeViscaUdp(regs, got, stop.Token) : FakeViscaTcp(regs, got, stop.Token);
            using var v = new ViscaCamera("127.0.0.1", p, udp);
            string kind = udp ? "VISCA/UDP" : "VISCA/TCP";
            await v.Prepare();
            Check($"{kind}: manual white balance + exposure compensation on", got.Contains("81-01-04-35-05-FF") && got.Contains("81-01-04-3E-02-FF"), string.Join(" ", got));
            await v.Set(v.Knobs.First(k => k.Id == "43"), 200);
            Check($"{kind}: red gain 200 sent as 0C 08", got.Contains("81-01-04-43-00-00-0C-08-FF"), got.LastOrDefault() ?? "");
            await v.Set(v.Knobs.First(k => k.Id == "49"), 11);
            var r = await v.Read();
            Check($"{kind}: reads every setting back", r.Count == 5 && r["43"] == 200 && r["49"] == 11, string.Join(",", r.Select(kv => kv.Key + "=" + kv.Value)));
            stop.Cancel();
        }
    }

    static byte[] Reply(byte[] m, Dictionary<byte, int> regs, List<string> got)
    {
        lock (got) got.Add(BitConverter.ToString(m));
        if (m.Length >= 5 && m[1] == 0x09) { int v = regs.GetValueOrDefault(m[3]); return new byte[] { 0x90, 0x50, 0, 0, (byte)(v >> 4), (byte)(v & 0xF), 0xFF }; }
        if (m.Length == 9 && m[1] == 0x01 && m[2] == 0x04) regs[m[3]] = (m[6] << 4) | m[7];
        return new byte[] { 0x90, 0x41, 0xFF, 0x90, 0x51, 0xFF };   // ack then completion, like a camera
    }

    static int FakeViscaTcp(Dictionary<byte, int> regs, List<string> got, CancellationToken ct)
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        _ = Task.Run(async () =>
        {
            using var c = await l.AcceptTcpClientAsync(ct);
            var s = c.GetStream(); var buf = new List<byte>(); var one = new byte[1];
            while (await s.ReadAsync(one, ct) > 0)
            {
                buf.Add(one[0]);
                if (one[0] != 0xFF) continue;
                await s.WriteAsync(Reply(buf.ToArray(), regs, got), ct); buf.Clear();
            }
        }, ct);
        ct.Register(l.Stop);
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static int FakeViscaUdp(Dictionary<byte, int> regs, List<string> got, CancellationToken ct)
    {
        var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await u.ReceiveAsync(ct);
                var reply = Reply(r.Buffer[8..], regs, got);
                // the Sony header wraps each reply message separately: ack and completion come as two packets
                foreach (var part in reply.Length == 6 ? new[] { reply[..3], reply[3..] } : new[] { reply })
                {
                    var pkt = new byte[8 + part.Length]; pkt[0] = 0x01; pkt[1] = 0x11; pkt[3] = (byte)part.Length;
                    Array.Copy(r.Buffer, 4, pkt, 4, 4); part.CopyTo(pkt, 8);
                    await u.SendAsync(pkt, r.RemoteEndPoint, ct);
                }
            }
        }, ct);
        ct.Register(u.Dispose);
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    // ---------- 2. matching ----------

    /// <summary>
    /// A camera that renders the same scene through its own settings and brand bias. Its picture shows a change only after
    /// a delay, like NDI HX plus a white balance ramp.
    /// </summary>
    sealed class SimCam : ICamera, IPicture
    {
        public required string Brand;
        public required double ExpBias, ConBias, RedBias, BlueBias, SatBias;
        public readonly Dictionary<string, int> V = new();
        readonly List<(DateTime at, Dictionary<string, int> v)> _hist = new();
        readonly DateTime _t0 = DateTime.UtcNow;
        readonly Random _rnd = new(7);
        public int Sets;
        public string WbMode = "auto";

        public IReadOnlyList<Knob> Knobs => Brand == "canon" ? Canon.Knobs : Visca.Knobs;
        static readonly CanonCamera Canon = new("127.0.0.1", 1);
        static readonly ViscaCamera Visca = new("127.0.0.1", 1, false);

        public void Init() { foreach (var k in Knobs) V[k.Id] = Brand == "canon" ? 0 : k.Max == 255 ? 128 : 7; lock (_hist) _hist.Add((DateTime.MinValue, new Dictionary<string, int>(V))); }
        void Snapshot() { lock (_hist) _hist.Add((DateTime.UtcNow, new Dictionary<string, int>(V))); }
        public Task Prepare() { WbMode = "manual"; return Task.CompletedTask; }
        public Task<string?> Mode() => Task.FromResult<string?>(WbMode);
        public Task SetMode(string mode) { WbMode = mode; return Task.CompletedTask; }
        public Task<Dictionary<string, int>> Read() { lock (_hist) return Task.FromResult(new Dictionary<string, int>(V)); }
        public Task Set(Knob k, int value) { lock (_hist) { V[k.Id] = Math.Clamp(value, k.Min, k.Max); Sets++; } Snapshot(); return Task.CompletedTask; }

        public long Count => (long)((DateTime.UtcNow - _t0).TotalMilliseconds / 40);   // 25 fps
        public bool Live => true;
        public string? Error => null;

        public (byte[] bgr, int w, int h, long n)? Latest()
        {
            Dictionary<string, int> v;
            lock (_hist) v = _hist.Last(h => h.at <= DateTime.UtcNow.AddMilliseconds(-200)).v;   // what the picture shows lags the settings
            int Get(string id) => v[id];
            bool canon = Brand == "canon";
            double exp = canon ? Math.Pow(2, Get("c.1.ae.brightness") / 8.0) : Math.Pow(2, (Get("4E") - 7) / 7.0);
            double con = canon ? 1 : 0.6 + Get("A2") * 0.06;
            double ped = canon ? Get("c.1.blacklevel") * 0.002 : 0;
            double rg = canon ? 1 + Get("c.1.wb.shift.rgain") * 0.006 : 0.5 + Get("43") / 255.0;
            double bg = canon ? 1 + Get("c.1.wb.shift.bgain") * 0.006 : 0.5 + Get("44") / 255.0;
            double sat = canon ? 1 : 0.5 + Get("49") * 0.07;
            int w = NdiPicture.W, h = 144;
            var o = new byte[w * h * 3];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = Scene(x * 8 / w, y * 4 / h);
                r *= exp * ExpBias * RedBias * rg; g *= exp * ExpBias; b *= exp * ExpBias * BlueBias * bg;
                double Y = 0.2126 * r + 0.7152 * g + 0.0722 * b, s = sat * SatBias;
                r = Y + (r - Y) * s; g = Y + (g - Y) * s; b = Y + (b - Y) * s;
                double Tone(double c) => Math.Clamp((Math.Pow(Math.Max(0, c), 1 / 2.2) - 0.5) * con * ConBias + 0.5 + ped, 0, 1) * 255 + _rnd.NextDouble() * 4 - 2;
                int i = (y * w + x) * 3;
                o[i] = (byte)Math.Clamp(Tone(b), 0, 255); o[i + 1] = (byte)Math.Clamp(Tone(g), 0, 255); o[i + 2] = (byte)Math.Clamp(Tone(r), 0, 255);
            }
            return (o, w, h, Count);
        }

        // a stage-ish scene: skin tones, greys, a blue backdrop, a red banner, plants
        static (double r, double g, double b) Scene(int cx, int cy) => ((cx + cy * 8) % 8) switch
        {
            0 => (0.45, 0.30, 0.22), 1 => (0.30, 0.20, 0.15), 2 => (0.18, 0.18, 0.18), 3 => (0.05, 0.08, 0.30),
            4 => (0.40, 0.06, 0.05), 5 => (0.08, 0.22, 0.07), 6 => (0.55, 0.55, 0.52), _ => (0.02, 0.02, 0.03),
        };

        public void Dispose() { }
    }

    static async Task Matching()
    {
        var sims = new Dictionary<string, SimCam>
        {
            ["ref"] = new() { Brand = "canon", ExpBias = 1, ConBias = 1, RedBias = 1, BlueBias = 1, SatBias = 1 },
            // a Fomako that starts warmer, brighter, punchier and more saturated than the Canon
            ["fom"] = new() { Brand = "visca", ExpBias = 1.35, ConBias = 1.15, RedBias = 1.12, BlueBias = 0.88, SatBias = 1.3 },
            // a second Canon that's off colour and too saturated: it has no saturation control, so that must be reported, not "fixed"
            ["can2"] = new() { Brand = "canon", ExpBias = 0.8, ConBias = 1, RedBias = 0.93, BlueBias = 1.08, SatBias = 1.25 },
        };
        foreach (var s in sims.Values) s.Init();
        var file = Path.Combine(Path.GetTempPath(), "ptzplus-selftest.json");
        File.Delete(file);
        using var rig = new Rig(file, cfg => sims.TryGetValue(cfg.Host, out var s) ? s : new ViscaCamera("127.0.0.1", 1, false), name => name == "" ? null : sims[name]);
        string? E(string json) => rig.Do((JsonObject)JsonNode.Parse(json)!);

        Check("refuses a camera with no IP", E("""{"cmd":"addCamera","brand":"canon","host":""}""") != null);
        Check("refuses an unknown brand", E("""{"cmd":"addCamera","brand":"sony","host":"1.2.3.4"}""") != null);
        foreach (var (host, brand, name) in new[] { ("ref", "canon", "Canon ref"), ("fom", "fomako", "Fomako"), ("can2", "canon", "Canon 2") })
            Check($"add {name}", E($$"""{"cmd":"addCamera","name":"{{name}}","brand":"{{brand}}","host":"{{host}}","ndi":"{{host}}"}""") == null);
        var st = JsonNode.Parse(rig.StateJson())!;
        string Id(string name) => st["cameras"]!.AsArray().First(c => c!["name"]!.ToString() == name)!["id"]!.ToString();
        Check("the first camera becomes the reference", st["reference"]!.ToString() == Id("Canon ref"));
        Check("refuses to match the reference to itself", E($$"""{"cmd":"match","id":"{{Id("Canon ref")}}"}""") != null);
        E("""{"cmd":"settings","settleMs":300}""");
        Check("won't match while a camera has no NDI feed, and says which", E("""{"cmd":"addCamera","name":"Blind","brand":"fomako","host":"blind"}""") == null
            && E("""{"cmd":"match"}""") is { } blindErr && blindErr.Contains("Blind") && E($$"""{"cmd":"removeCamera","id":"{{JsonNode.Parse(rig.StateJson())!["cameras"]!.AsArray().First(c => c!["name"]!.ToString() == "Blind")!["id"]}}"}""") == null);
        Check("refuses a box outside the picture", E("""{"cmd":"box","x0":0.5,"y0":0.2,"x1":1.4,"y1":0.8}""") != null);

        var refLook = Look.Average(Enumerable.Range(0, 5).Select(_ => { var f = sims["ref"].Latest()!.Value; return Look.Measure(f.bgr, f.w, f.h); }).ToList());
        var fomBefore = Look.Measure(sims["fom"].Latest()!.Value.bgr, NdiPicture.W, 144);
        var start = new Dictionary<string, int>(sims["fom"].V);
        Check("no NDI feed is opened before anyone needs one", !st["cameras"]!.AsArray().Any(c => (bool)c!["picture"]!));
        var t0 = DateTime.UtcNow;
        Check("match starts", E("""{"cmd":"match"}""") == null);
        Check("a second match is refused while one runs", E("""{"cmd":"match"}""") != null);
        while ((bool)JsonNode.Parse(rig.StateJson())!["matching"]! && (DateTime.UtcNow - t0).TotalSeconds < 240) await Task.Delay(200);
        st = JsonNode.Parse(rig.StateJson())!;
        Check("match finishes", !(bool)st["matching"]!, $"{(DateTime.UtcNow - t0).TotalSeconds:0}s, step: {st["matchStep"]}");
        Check("the reference camera was never touched", sims["ref"].Sets == 0);

        await Task.Delay(400);
        var fomAfter = Look.Average(Enumerable.Range(0, 5).Select(_ => { var f = sims["fom"].Latest()!.Value; return Look.Measure(f.bgr, f.w, f.h); }).ToList());
        foreach (var a in Matcher.Order)
        {
            double before = fomBefore.Of(a) - refLook.Of(a), after = fomAfter.Of(a) - refLook.Of(a);
            Check($"Fomako {a} matched", Math.Abs(after) <= Look.Tolerance(a) * 2, $"off by {before:0.###} before, {after:0.###} after");
        }
        var fom = st["cameras"]!.AsArray().First(c => c!["name"]!.ToString() == "Fomako")!;
        Check("Fomako: nothing left over", (fom["leftover"]?.AsArray().Count ?? 0) == 0, fom["leftover"]?.ToJsonString() ?? "");
        var can2 = st["cameras"]!.AsArray().First(c => c!["name"]!.ToString() == "Canon 2")!;
        var lo = can2["leftover"]?.AsArray().Select(x => x!.ToString()).ToList() ?? new();
        Check("Canon 2: says saturation is left because it has no control for it", lo.Any(t => t.Contains("saturated") && t.Contains("no control")), string.Join(" | ", lo));
        Check("Canon 2: colour matched", !lo.Any(t => t.Contains(" red") || t.Contains(" blue")), string.Join(" | ", lo));
        Check("Canon 2: everything left over says why", lo.All(t => t.Contains(':')), string.Join(" | ", lo));
        Log.AppendLine($"      Fomako settings {string.Join(" ", start.Select(kv => kv.Key + "=" + kv.Value))}  ->  {string.Join(" ", sims["fom"].V.Select(kv => kv.Key + "=" + kv.Value))}");
        Log.AppendLine($"      Canon 2 settings -> {string.Join(" ", sims["can2"].V.Select(kv => kv.Key + "=" + kv.Value))}; took {(DateTime.UtcNow - t0).TotalSeconds:0}s");

        Check("undo", E("""{"cmd":"undo"}""") == null);
        Check("undo puts the Fomako back exactly", start.All(kv => sims["fom"].V[kv.Key] == kv.Value), string.Join(" ", sims["fom"].V.Select(kv => kv.Key + "=" + kv.Value)));
        Check("undo puts white balance back on auto", sims["fom"].WbMode == "auto" && sims["can2"].WbMode == "auto");
        Check("a second undo has nothing to do", E("""{"cmd":"undo"}""") != null);

        // stop part-way: the cameras keep what they had, and undo still works
        E("""{"cmd":"match"}"""); await Task.Delay(1500); E("""{"cmd":"stop"}""");
        t0 = DateTime.UtcNow;
        while ((bool)JsonNode.Parse(rig.StateJson())!["matching"]! && (DateTime.UtcNow - t0).TotalSeconds < 10) await Task.Delay(100);
        st = JsonNode.Parse(rig.StateJson())!;
        Check("stop", !(bool)st["matching"]! && st["matchStep"]!.ToString().StartsWith("Stopped"), st["matchStep"]!.ToString());
        Check("undo after stop", E("""{"cmd":"undo"}""") == null && start.All(kv => sims["fom"].V[kv.Key] == kv.Value));

        rig.IdleGrace = TimeSpan.Zero; rig.Pictures();
        Check("feeds close once nobody's looking", !JsonNode.Parse(rig.StateJson())!["cameras"]!.AsArray().Any(c => (bool)c!["picture"]!));
        Check("settings saved", File.Exists(file) && File.ReadAllText(file).Contains("\"SettleMs\": 300"));
        File.Delete(file);
    }
}
