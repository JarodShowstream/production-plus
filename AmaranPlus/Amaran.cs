using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AmaranPlus;

/// <summary>
/// Talks to the amaran Desktop app's local WebSocket (default ws://127.0.0.1:60124). Every bit of its (unofficial, undocumented)
/// protocol lives in this file, so an amaran update means patching here only.
/// Protocol from the MIT-licensed npm package amaran-light-cli (dist/deviceControl/lightControl.js, lightControlCommands.js).
/// </summary>
public sealed class AmaranLink
{
    public const string DefaultUrl = "ws://127.0.0.1:60124";
    static readonly Regex LightId = new(@"^[A-Z0-9]+-[A-Z0-9]+$");

    public sealed record Device(string Id, string Name);

    ClientWebSocket? _ws;
    readonly SemaphoreSlim _sendLock = new(1, 1);
    // replies are matched by (action, node id); the oldest waiter for that pair gets the reply
    readonly ConcurrentDictionary<string, ConcurrentQueue<TaskCompletionSource<JsonNode?>>> _waiting = new();

    public string Url { get; set; } = DefaultUrl;
    public string? ConnectedUrl { get; private set; }
    public bool Connected => _ws?.State == WebSocketState.Open;
    public event Action? ConnectionChanged;
    public Action<string>? Log;

    /// <summary>Keeps a connection open, retrying every 3 s; tries the configured address, then looks for the port the amaran process listens on.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            foreach (var url in Candidates())
            {
                var ws = new ClientWebSocket();
                try
                {
                    using var to = CancellationTokenSource.CreateLinkedTokenSource(ct); to.CancelAfter(2000);
                    await ws.ConnectAsync(new Uri(url), to.Token);
                    _ws = ws; ConnectedUrl = url;
                    Log?.Invoke("connected to the amaran app at " + url);
                    ConnectionChanged?.Invoke();
                    await ReadLoop(ws, ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested) { }
                finally
                {
                    if (_ws == ws) { _ws = null; ConnectedUrl = null; ConnectionChanged?.Invoke(); }
                    ws.Dispose();
                    foreach (var q in _waiting.Values) while (q.TryDequeue(out var t)) t.TrySetResult(null);
                }
                if (ConnectedUrl == null && _wasConnected) { _wasConnected = false; break; }
            }
            try { await Task.Delay(3000, ct); } catch { }
        }
    }
    bool _wasConnected;

    IEnumerable<string> Candidates()
    {
        yield return Url;
        var port = DiscoverPort();
        if (port != null && !Url.Contains(":" + port)) yield return $"ws://127.0.0.1:{port}";
    }

    /// <summary>The TCP port the amaran process is listening on (tasklist + netstat), or null.</summary>
    public static int? DiscoverPort()
    {
        try
        {
            var pids = Process.GetProcesses().Where(p => p.ProcessName.Contains("amaran", StringComparison.OrdinalIgnoreCase) && !p.ProcessName.Contains("plus", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Id).ToHashSet();
            if (pids.Count == 0) return null;
            var psi = new ProcessStartInfo("netstat", "-ano -p tcp") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd(); p.WaitForExit(3000);
            foreach (var line in output.Split('\n'))
            {
                var c = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (c.Length >= 5 && c[3] == "LISTENING" && int.TryParse(c[4], out var pid) && pids.Contains(pid) && int.TryParse(c[1][(c[1].LastIndexOf(':') + 1)..], out var port))
                    return port;
            }
        }
        catch { }
        return null;
    }

    async Task ReadLoop(ClientWebSocket ws, CancellationToken ct)
    {
        _wasConnected = true;
        var buf = new byte[1 << 16];
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);
            JsonNode? m;
            try { m = JsonNode.Parse(ms.ToArray()); } catch { continue; }
            if (m is not JsonObject) continue;
            var action = Str(m["action"]) ?? Str(m["request"]?["type"]);
            var node = Str(m["node_id"]) ?? Str(m["request"]?["node_id"]) ?? Str(m["data"]?["node_id"]);
            if (action != null && _waiting.TryGetValue(Key(action, node), out var q) && q.TryDequeue(out var t)) t.TrySetResult(m);
        }
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static string Key(string action, string? node) => action + "|" + node;

    /// <summary>Sends one command and waits up to <paramref name="timeoutMs"/> for its reply (null if none). code 0 = success.</summary>
    public async Task<JsonNode?> Request(string type, string? nodeId, object? args, int timeoutMs = 1000)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open) return null;
        var msg = new JsonObject { ["version"] = 1, ["client_id"] = "suite", ["type"] = type, ["action"] = type };
        if (nodeId != null) msg["node_id"] = nodeId;
        msg["args"] = args == null ? new JsonObject() : JsonSerializer.SerializeToNode(args);
        msg["request"] = new JsonObject { ["type"] = type };
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.GetOrAdd(Key(type, nodeId), _ => new()).Enqueue(tcs);
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(msg.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None); }
        catch { tcs.TrySetResult(null); }
        finally { _sendLock.Release(); }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        if (done != tcs.Task) { tcs.TrySetResult(null); return null; }   // a reply that never comes counts as done
        return tcs.Task.Result;
    }

    public static bool Ok(JsonNode? reply) => reply?["code"] is JsonValue c && c.TryGetValue<int>(out var n) && n == 0;

    // ---- the commands we use ----
    public Task<JsonNode?> SetCct(string id, int cct, int intensity) => Request("set_cct", id, new { cct, intensity });
    public Task<JsonNode?> SetIntensity(string id, int intensity) => Request("set_intensity", id, new { intensity });
    public Task<JsonNode?> SetSleep(string id, bool sleep) => Request("set_sleep", id, new { sleep });

    public async Task<List<Device>> Devices()
    {
        var r = await Request("get_device_list", null, null, 3000);
        var list = r?["data"]?["data"] as JsonArray ?? r?["data"] as JsonArray;
        var outp = new List<Device>();
        if (list == null) return outp;
        foreach (var d in list)
        {
            var id = Str(d?["node_id"]) ?? Str(d?["id"]);
            if (id == null || !LightId.IsMatch(id)) continue;
            outp.Add(new Device(id, Str(d?["device_name"]) ?? Str(d?["name"]) ?? id));
        }
        return outp;
    }

    /// <summary>The light's colour-temperature range, or null if it doesn't say.</summary>
    public async Task<(int min, int max)?> CctRange(string id)
    {
        var r = await Request("get_node_config", id, null, 2000);
        var d = r?["data"]?["data"] as JsonObject ?? r?["data"] as JsonObject;
        int? Get(string k) => d?[k] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
        var min = Get("cct_min") ?? Get("product_cct_min");
        var max = Get("cct_max") ?? Get("product_cct_max");
        return min != null && max != null && min <= max ? (min.Value, max.Value) : null;
    }
}
