using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AmaranPlus;

/// <summary>
/// AmaranPlus.exe --selftest out.txt : a fake amaran app (answers the commands Amaran+ uses and logs when each message arrives),
/// then the handoff's checks: lights move together, recall blends with no jump, a fast sweep leaves no backlog, a recall mid-fade starts where the light is.
/// </summary>
public static class SelfTest
{
    sealed record Msg(double T, string Type, string? Node, JsonNode? Args);

    sealed class FakeAmaran
    {
        public readonly ConcurrentQueue<Msg> Log = new();
        public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public readonly List<(string id, string name, int min, int max)> Lights = new();
        public int Port;
        WebApplication? _app;

        public async Task Start()
        {
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
            var b = WebApplication.CreateSlimBuilder();
            b.WebHost.UseUrls($"http://127.0.0.1:{Port}");
            b.Logging.ClearProviders();
            _app = b.Build();
            _app.UseWebSockets();
            _app.Map("/", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                var buf = new byte[65536];
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    var m = JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, r.Count))!;
                    string type = m["type"]!.GetValue<string>(); string? node = m["node_id"]?.GetValue<string>();
                    Log.Enqueue(new Msg(Clock.Elapsed.TotalSeconds, type, node, m["args"]?.DeepClone()));
                    JsonNode data = type switch
                    {
                        "get_device_list" => new JsonObject { ["data"] = new JsonArray(Lights.Select(x => (JsonNode)new JsonObject { ["node_id"] = x.id, ["device_name"] = x.name }).Append(new JsonObject { ["node_id"] = "group-1", ["name"] = "not a light" }).ToArray()) },
                        "get_node_config" => Lights.First(x => x.id == node) is var x ? new JsonObject { ["cct_min"] = x.min, ["cct_max"] = x.max } : new JsonObject(),
                        _ => new JsonObject(),
                    };
                    var reply = new JsonObject { ["code"] = 0, ["action"] = type, ["node_id"] = node, ["data"] = data };
                    await ws.SendAsync(Encoding.UTF8.GetBytes(reply.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
                }
            });
            await _app.StartAsync();
        }
        public Task Stop() => _app!.StopAsync();
    }

    public static async Task<(int code, string report)> Run()
    {
        var sb = new StringBuilder(); int fails = 0;
        void Check(string name, bool ok, string detail) { sb.AppendLine($"{(ok ? "PASS" : "FAIL")} {name}: {detail}"); if (!ok) fails++; }

        var fake = new FakeAmaran();
        for (int i = 1; i <= 8; i++) fake.Lights.Add(($"AB{i:00}-CD{i:00}", $"Light {i}", i == 8 ? 5600 : 2500, i == 8 ? 5600 : 7500));   // light 8 is daylight-only
        await fake.Start();
        var dir = Path.Combine(Path.GetTempPath(), "AmaranPlusSelfTest-" + Guid.NewGuid().ToString("N")[..6]);
        var rig = new Rig(Path.Combine(dir, "settings.json"));
        rig.S.Settings.AmaranUrl = rig.Link.Url = $"ws://127.0.0.1:{fake.Port}";
        using var cts = new CancellationTokenSource();
        rig.Start(cts.Token);
        try
        {
            var t0 = DateTime.UtcNow;
            while (rig.S.Lights.Count(l => l.Present) < 8 && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(10)) await Task.Delay(50);
            Check("devices", rig.S.Lights.Count == 8 && rig.S.Lights.All(l => l.Present && !l.Enabled), $"{rig.S.Lights.Count} lights found (the non-light entry skipped), all waiting to be added");
            Check("cct range", rig.S.Lights[0].CctMin == 2500 && rig.S.Lights[7].CctMax == 5600, $"light 1 {rig.S.Lights[0].CctMin}-{rig.S.Lights[0].CctMax}K, light 8 {rig.S.Lights[7].CctMin}-{rig.S.Lights[7].CctMax}K");
            foreach (var l in rig.S.Lights) rig.Do(new JsonObject { ["cmd"] = "setLightEnabled", ["id"] = l.Id, ["on"] = true });
            rig.Do(Cmd("setLevel", "all", 100)); rig.Do(Cmd("setCct", "all", 5600)); rig.Do(Cmd("setMaster", null, 100));
            await Settle(rig, fake);

            // 1. a master fade moves every light together: each one hears about it at least every lights × gap (+ slack)
            Clear(fake);
            double start = fake.Clock.Elapsed.TotalSeconds;
            rig.Do(Cmd("setMaster", null, 0, fade: 1.5));
            await Task.Delay(2200);
            var msgs = fake.Log.ToList();
            double worstGap = 0; int least = int.MaxValue;
            foreach (var l in rig.S.Lights)
            {
                var ts = msgs.Where(m => m.Node == l.Id && m.T < start + 1.5).Select(m => m.T).Prepend(start).ToList();
                least = Math.Min(least, ts.Count - 1);
                for (int i = 1; i < ts.Count; i++) worstGap = Math.Max(worstGap, ts[i] - ts[i - 1]);
            }
            bool allSlept = rig.S.Lights.All(l => msgs.Any(m => m.Node == l.Id && m.Type == "set_sleep" && m.Args?["sleep"]?.GetValue<bool>() == true));
            Check("together", worstGap < 8 * 0.040 + 0.25 && least >= 3, $"longest wait for any light {worstGap * 1000:0} ms, fewest updates {least}");
            Check("sleep at zero", allSlept, "every light got set_sleep true at 0");
            Check("daylight light", msgs.Any(m => m.Node == rig.S.Lights[7].Id && m.Type == "set_intensity") && !msgs.Any(m => m.Node == rig.S.Lights[7].Id && m.Type == "set_cct"), "light 8 gets set_intensity only");

            // 2. a preset recall blends: sample the engine every 10 ms, no step bigger than the ease curve allows
            rig.Do(Cmd("setMaster", null, 100)); rig.Do(Cmd("setLevel", "all", 100));
            rig.Do(new JsonObject { ["cmd"] = "savePreset", ["name"] = "Full", ["target"] = "all" });
            rig.Do(Cmd("setLevel", "all", 20)); rig.Do(Cmd("setCct", "all", 3200));
            rig.Do(new JsonObject { ["cmd"] = "savePreset", ["name"] = "Low warm", ["target"] = "all", ["blend"] = 1 });
            rig.Do(new JsonObject { ["cmd"] = "recallPreset", ["id"] = "Full", ["fade"] = 0 });
            await Settle(rig, fake);
            var samples = new List<(double lvl, double cct)>();
            rig.Do(new JsonObject { ["cmd"] = "recallPreset", ["id"] = "Low warm" });
            for (int i = 0; i < 130; i++) { samples.Add((rig.S.Lights[0].Level, rig.S.Lights[0].Cct)); await Task.Delay(10); }
            double maxStep = samples.Zip(samples.Skip(1), (a, b) => Math.Abs(b.lvl - a.lvl)).Max();
            bool monotonic = samples.Zip(samples.Skip(1), (a, b) => b.lvl <= a.lvl + 0.001).All(x => x);
            Check("blend", maxStep < 12 && monotonic && Math.Abs(samples[^1].lvl - 20) < 0.5 && Math.Abs(samples[^1].cct - 3200) < 1 && samples.Count(s => s.lvl < 99.5 && s.lvl > 20.5) > 20,
                $"largest step {maxStep:0.0}% per sample, ends at {samples[^1].lvl:0.#}% {samples[^1].cct:0}K, {samples.Count(s => s.lvl < 99.5 && s.lvl > 20.5)} in-between samples");
            Check("preset active", rig.StateJson().Contains("\"activePreset\":\"Low warm\""), "Low warm shows as active");

            // 3. a fast sweep (200 moves in 0.4 s) leaves no backlog: every light is at the last value soon after
            await Settle(rig, fake); Clear(fake);
            for (int i = 0; i < 200; i++) { rig.Do(Cmd("setMaster", null, (i * 7) % 100)); await Task.Delay(2); }
            rig.Do(Cmd("setMaster", null, 50));
            double end = fake.Clock.Elapsed.TotalSeconds;
            int want = (int)Math.Round(20 * 50 / 100.0 * 10);
            await Task.Delay(800);
            msgs = fake.Log.ToList();
            double caughtUp = rig.S.Lights.Max(l => msgs.LastOrDefault(m => m.Node == l.Id)?.T ?? 99) - end;
            bool atLast = rig.S.Lights.All(l => msgs.LastOrDefault(m => m.Node == l.Id && m.Type.StartsWith("set_") && m.Type != "set_sleep")?.Args?["intensity"]?.GetValue<int>() == want);
            Check("no backlog", atLast && caughtUp < 8 * 0.040 + 0.3 && msgs.Count < 200, $"{msgs.Count} messages for 201 moves, all lights at {want} within {caughtUp * 1000:0} ms of the last move");

            // 4. a recall in the middle of a fade starts from where the light is
            rig.Do(Cmd("setLevel", "all", 0)); await Task.Delay(100);
            rig.Do(Cmd("setLevel", "all", 100, fade: 2)); await Task.Delay(1000);
            double before = rig.S.Lights[0].Level;
            rig.Do(new JsonObject { ["cmd"] = "recallPreset", ["id"] = "Low warm" });
            await Task.Delay(30);
            double after = rig.S.Lights[0].Level;
            Check("interrupt", before > 20 && before < 95 && Math.Abs(after - before) < 5, $"{before:0.0}% just before the recall, {after:0.0}% just after");

            // 5. blackout remembers the master
            rig.Do(Cmd("setMaster", null, 70)); rig.Do(new JsonObject { ["cmd"] = "blackout", ["mode"] = "on" }); rig.Do(new JsonObject { ["cmd"] = "blackout", ["mode"] = "toggle" });
            Check("blackout", Math.Abs(rig.S.Master - 70) < 0.01 && !rig.S.Blackout, $"master back to {rig.S.Master}% after blackout on and off");
            Check("bad command", rig.Do(new JsonObject { ["cmd"] = "recallPreset", ["id"] = "nope" }) != null && rig.Do(new JsonObject { ["cmd"] = "fly" }) != null, "unknown preset and command are refused");
        }
        finally
        {
            cts.Cancel();
            await fake.Stop();
            try { Directory.Delete(dir, true); } catch { }
        }
        sb.AppendLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
        return (fails == 0 ? 0 : 1, sb.ToString());
    }

    static JsonObject Cmd(string cmd, string? target, double value, double? fade = null)
    {
        var c = new JsonObject { ["cmd"] = cmd, ["value"] = value };
        if (target != null) c["target"] = target;
        if (fade != null) c["fade"] = fade;
        return c;
    }
    static void Clear(FakeAmaran f) { while (f.Log.TryDequeue(out _)) { } }
    static async Task Settle(Rig r, FakeAmaran f) { await Task.Delay(8 * 40 * 3 + 300); }
}
