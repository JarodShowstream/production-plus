using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TimerPlus;

/// <summary>
/// Talks to the Bitfocus Companion running on this PC (Companion 4.x) the same way its own web UI does:
/// tRPC over a WebSocket at ws://127.0.0.1:&lt;admin port&gt;/trpc. Used to install the Production+ module
/// and to put the Timer+ page onto a Stream Deck page — live, without restarting Companion.
/// </summary>
public sealed class CompanionLink : IAsyncDisposable
{
    public const string ModuleId = "showstream-productionplus";

    private readonly ClientWebSocket _ws = new();
    private readonly Dictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly object _gate = new();
    private int _nextId = 1;
    private Task? _reader;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    private CompanionLink(int port) { Port = port; }

    /// <summary>Companion's admin port: from its launcher config (http_port), else the default 8000.</summary>
    public static int FindPort()
    {
        try
        {
            var cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "companion", "config.json");
            if (File.Exists(cfg))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfg));
                if (doc.RootElement.TryGetProperty("http_port", out var p) && p.TryGetInt32(out var port) && port > 0) return port;
            }
        }
        catch { }
        return 8000;
    }

    /// <summary>Installed versions of the module in Companion's modules folder (empty if none).</summary>
    public static List<string> InstalledModuleVersions()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "companion", "modules");
        if (!Directory.Exists(dir)) return new();
        return Directory.GetDirectories(dir, ModuleId + "-*").Select(d => Path.GetFileName(d)[(ModuleId.Length + 1)..]).OrderBy(v => v).ToList();
    }

    public static async Task<CompanionLink> ConnectAsync(int port, CancellationToken ct = default)
    {
        var link = new CompanionLink(port);
        link._ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try { await link._ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/trpc"), timeout.Token); }
        catch (Exception ex) { throw new InvalidOperationException($"Companion isn't running on this PC (nothing answered on port {port}).", ex); }
        link._reader = Task.Run(link.ReadLoop);
        return link;
    }

    private async Task ReadLoop()
    {
        var buf = new byte[64 * 1024];
        try
        {
            while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buf, _cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                var text = Encoding.UTF8.GetString(ms.ToArray());
                if (text == "PING") { await SendRaw("PONG"); continue; }
                JsonNode? msg;
                try { msg = JsonNode.Parse(text); } catch { continue; }
                if (msg?["id"] is not JsonValue idv || !idv.TryGetValue<int>(out var id)) continue;
                TaskCompletionSource<JsonNode?>? tcs;
                lock (_gate) _pending.TryGetValue(id, out tcs);
                if (tcs == null) continue;
                if (msg["error"] is JsonNode err)
                {
                    string m = err["message"]?.GetValue<string>() ?? err.ToJsonString();
                    lock (_gate) _pending.Remove(id);
                    tcs.TrySetException(new InvalidOperationException(m));
                    continue;
                }
                var result = msg["result"];
                string type = result?["type"]?.GetValue<string>() ?? "data";
                if (type == "started") continue;                         // subscription acknowledged
                if (type == "stopped") { lock (_gate) _pending.Remove(id); tcs.TrySetResult(null); continue; }
                lock (_gate) _pending.Remove(id);
                tcs.TrySetResult(result?["data"]?.DeepClone());
            }
        }
        catch { }
        finally
        {
            lock (_gate) foreach (var t in _pending.Values) t.TrySetException(new InvalidOperationException("Companion closed the connection."));
        }
    }

    private readonly SemaphoreSlim _send = new(1, 1);
    private async Task SendRaw(string s)
    {
        await _send.WaitAsync();
        try { await _ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, _cts.Token); }
        finally { _send.Release(); }
    }

    private async Task<JsonNode?> Request(string method, string path, object? input, TimeSpan? timeout = null)
    {
        int id;
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) { id = _nextId++; _pending[id] = tcs; }
        var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = new JsonObject { ["path"] = path, ["input"] = input == null ? null : JsonSerializer.SerializeToNode(input) } };
        await SendRaw(msg.ToJsonString());
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(20)));
        if (done != tcs.Task) { lock (_gate) _pending.Remove(id); throw new TimeoutException($"Companion didn't answer ({path})."); }
        var data = await tcs.Task;
        if (method == "subscription") await SendRaw(new JsonObject { ["id"] = id, ["method"] = "subscription.stop" }.ToJsonString());
        return data;
    }

    public Task<JsonNode?> Mutation(string path, object? input) => Request("mutation", path, input);
    public Task<JsonNode?> Query(string path, object? input) => Request("query", path, input);
    /// <summary>First value of a subscription (e.g. the initial state), then stop it.</summary>
    public Task<JsonNode?> First(string path, object? input = null) => Request("subscription", path, input);

    /// <summary>Companion's chunked upload: start → uploadChunk… → complete (SHA-1 checked). Returns complete's result.</summary>
    public async Task<JsonNode?> Upload(string basePath, string name, byte[] data)
    {
        var session = (await Mutation(basePath + ".start", new { name, size = data.Length }))?.GetValue<string>()
                      ?? throw new InvalidOperationException("Companion didn't start the upload.");
        const int chunk = 512 * 1024;
        for (int off = 0; off < data.Length; off += chunk)
        {
            int n = Math.Min(chunk, data.Length - off);
            await Mutation(basePath + ".uploadChunk", new { sessionId = session, offset = off, data = Convert.ToBase64String(data, off, n) });
        }
        string sha = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
        return await Request("mutation", basePath + ".complete", new { sessionId = session, expectedChecksum = sha }, TimeSpan.FromSeconds(60));
    }

    // ===================================================================== the two jobs

    /// <summary>Install (or update) the Production+ module from its .tgz package. Companion loads it straight away.</summary>
    public Task InstallModule(byte[] tgz) => Upload("connections.modulesManager.bundleUpload", "showstream-productionplus.tgz", tgz);

    /// <summary>Existing connections: id → (module type, label).</summary>
    public async Task<Dictionary<string, (string type, string label)>> Connections()
    {
        var list = await First("connections.watch");
        var map = new Dictionary<string, (string, string)>();
        // first value is [{ type: "init", info: { id: { instance_type, label, … } } }]
        var info = list?.AsArray().FirstOrDefault(x => x?["type"]?.GetValue<string>() == "init")?["info"]?.AsObject();
        if (info != null)
            foreach (var (id, c) in info)
                if (c != null) map[id] = (c["instance_type"]?.GetValue<string>() ?? "", c["label"]?.GetValue<string>() ?? "");
        return map;
    }

    /// <summary>
    /// Replace one Stream Deck page with the Timer+ page. Uses the existing Production+ connection if there is one,
    /// otherwise the import creates it. Returns the connection label the page ended up using.
    /// </summary>
    public async Task<string> ImportPage(byte[] pageFile, int targetPage)
    {
        var page = JsonNode.Parse(pageFile)!;
        string importedId = page["instances"]!.AsObject().First().Key;
        var existing = (await Connections()).FirstOrDefault(c => c.Value.type == ModuleId);

        var prepared = await Upload("importExport.prepareImport", "Timer+ page.companionconfig", pageFile);
        // complete returns [error, summary]
        if (prepared is JsonArray arr && arr.Count > 0 && arr[0] is JsonValue ev && ev.TryGetValue<string>(out var err) && !string.IsNullOrEmpty(err))
            throw new InvalidOperationException("Companion rejected the page: " + err);

        var remap = new Dictionary<string, string>();
        if (existing.Key != null) remap[importedId] = existing.Key;
        await Mutation("importExport.importSinglePage", new { targetPage, sourcePage = 1, connectionIdRemapping = remap });
        return existing.Key != null ? existing.Value.label : "prodplus";
    }

    /// <summary>Pages that have no buttons on them (only page up/down/number), so the page can go there safely.</summary>
    public static async Task<List<int>> EmptyPages(int port, int max = 99)
    {
        var result = new List<int>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        for (int p = 1; p <= max; p++)
        {
            string json;
            try { json = await http.GetStringAsync($"http://127.0.0.1:{port}/int/export/page/{p}?format=json"); }
            catch { break; }   // past the last page
            try
            {
                using var doc = JsonDocument.Parse(json);
                bool any = false;
                if (doc.RootElement.TryGetProperty("page", out var pg) && pg.TryGetProperty("controls", out var rows))
                    foreach (var row in rows.EnumerateObject())
                        foreach (var cell in row.Value.EnumerateObject())
                            if (cell.Value.TryGetProperty("type", out var t) && t.GetString() is "button" or "button-layered") any = true;
                if (!any) result.Add(p);
            }
            catch { }
        }
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        try { if (_ws.State == WebSocketState.Open) await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
        _cts.Cancel();
        if (_reader != null) try { await _reader; } catch { }
        _ws.Dispose();
    }
}
