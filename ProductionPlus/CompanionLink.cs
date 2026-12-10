using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProductionPlus;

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
        return Directory.GetDirectories(dir, ModuleId + "-*").Select(d => Path.GetFileName(d)[(ModuleId.Length + 1)..]).OrderBy(VersionKey).ToList();
    }

    // "1.10.0" after "1.9.0" (a plain string sort puts it first); unparseable names sort first
    static Version VersionKey(string v) => Version.TryParse(v.Split('-')[0], out var p) ? p : new Version(0, 0);

    /// <summary>
    /// Companion pins every connection to one module version (update policy "manual"), so installing a newer module
    /// leaves the connection on the old one and the versions pile up. Move every Production+ connection to the newest
    /// installed version, then remove the versions no connection uses. Returns how many connections were moved.
    /// </summary>
    public async Task<int> UseNewestModule()
    {
        var versions = InstalledModuleVersions();
        if (versions.Count == 0) return 0;
        string newest = versions[^1];
        int moved = 0;
        foreach (var (id, c) in await Connections())
            if (c.type == ModuleId && c.version != newest)
                try { await Mutation("connections.setModuleAndVersion", new { connectionId = id, moduleId = ModuleId, versionId = newest }); moved++; }
                catch (Exception ex) when (IsMissingRoute(ex)) { return moved; }   // older Companion: leave its versions alone
        foreach (var old in versions.Take(versions.Count - 1))
            try { await Mutation("connections.modulesManager.uninstallModule", new { moduleId = ModuleId, versionId = old }); }
            catch { }   // still in use somewhere, or this Companion can't: harmless to keep
        return moved;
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
        // Companion versions differ in how the finished upload is checked (SHA-1, SHA-256 or no checksum);
        // a rejected input leaves the session open, so try each form in turn.
        string sha1 = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
        string sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        object[] forms =
        {
            new { sessionId = session, expectedChecksum = sha1 },
            new { sessionId = session, expectedChecksum = sha256 },
            new { sessionId = session, checksum = sha256 },
            new { sessionId = session },
        };
        Exception? last = null;
        foreach (var input in forms)
        {
            try { return await Request("mutation", basePath + ".complete", input, TimeSpan.FromSeconds(60)); }
            catch (Exception ex) when (ex.Message.Contains("malformed input", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("Invalid input", StringComparison.OrdinalIgnoreCase)) { last = ex; }
        }
        try { await Mutation(basePath + ".cancel", new { sessionId = session }); } catch { }
        throw last!;
    }

    // ===================================================================== the two jobs

    // Companion has moved its upload procedures between versions; try each known route.
    static readonly string[] ModuleUploadRoutes =
    {
        "connections.modulesManager.bundleUpload",   // 4.1
        "connections.modulesManager.moduleUpload",
        "connections.modulesManager.upload",
        "modulesManager.bundleUpload",
        "modules.bundleUpload",
        "instances.modulesManager.bundleUpload",
    };

    static bool IsMissingRoute(Exception ex) => ex.Message.Contains("procedure on path", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("No \"", StringComparison.Ordinal);

    /// <summary>
    /// Install (or update) the Production+ module from its .tgz package. Returns true when Companion took it live;
    /// false when it was copied into Companion's modules folder instead (Companion then needs a restart).
    /// </summary>
    public async Task<bool> InstallModule(byte[] tgz)
    {
        Exception? last = null;
        foreach (var route in ModuleUploadRoutes)
        {
            JsonNode? said;
            try { said = await Upload(route, "showstream-productionplus.tgz", tgz); }
            catch (Exception ex) when (IsMissingRoute(ex)) { last = ex; continue; }
            catch (Exception) { break; }   // the route exists but this Companion won't take the upload: use the folder instead
            // Companion answers null when it took the package, or a message: "already exists" means that version is loaded (fine), anything else is a refusal
            if (said is JsonValue v && v.TryGetValue<string>(out var msg) && !string.IsNullOrEmpty(msg) && !msg.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Companion refused the module: " + msg);
            return true;
        }
        InstallModuleToFolder(tgz);
        return false;
    }

    /// <summary>
    /// Fallback for Companion versions without a known upload route: unpack the package into Companion's user
    /// modules folder (%APPDATA%\companion\modules\&lt;id&gt;-&lt;version&gt;), which Companion scans when it starts.
    /// </summary>
    public static string InstallModuleToFolder(byte[] tgz)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "companion", "modules");
        Directory.CreateDirectory(root);
        string tmp = Path.Combine(Path.GetTempPath(), "prodplus-module-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            using (var gz = new System.IO.Compression.GZipStream(new MemoryStream(tgz), System.IO.Compression.CompressionMode.Decompress))
                System.Formats.Tar.TarFile.ExtractToDirectory(gz, tmp, overwriteFiles: true);
            var pkg = Directory.GetDirectories(tmp).FirstOrDefault() ?? throw new InvalidDataException("Empty module package.");
            using var man = JsonDocument.Parse(File.ReadAllText(Path.Combine(pkg, "companion", "manifest.json")));
            string id = man.RootElement.GetProperty("id").GetString()!, ver = man.RootElement.GetProperty("version").GetString()!;
            var dest = Path.Combine(root, $"{id}-{ver}");
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            CopyDir(pkg, dest);
            return dest;
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>Existing connections: id → (module type, label, module version).</summary>
    public async Task<Dictionary<string, (string type, string label, string version)>> Connections()
    {
        // "connections" in Companion 4.1; other versions call them "instances". If neither answers, return none:
        // the page import then creates the Production+ connection itself.
        JsonNode? list = null;
        foreach (var route in new[] { "connections.watch", "instances.watch" })
        {
            try { list = await First(route); break; }
            catch (Exception ex) when (IsMissingRoute(ex)) { }
        }
        if (list == null) return new Dictionary<string, (string type, string label, string version)>();
        var map = new Dictionary<string, (string, string, string)>();
        // first value is [{ type: "init", info: { id: { instance_type, label, … } } }]
        var info = list?.AsArray().FirstOrDefault(x => x?["type"]?.GetValue<string>() == "init")?["info"]?.AsObject();
        if (info != null)
            foreach (var (id, c) in info)
                if (c != null) map[id] = (c["instance_type"]?.GetValue<string>() ?? "", c["label"]?.GetValue<string>() ?? "", c["moduleVersionId"]?.ToString() ?? "");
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

        JsonNode? prepared;
        try { prepared = await Upload("importExport.prepareImport", "Timer+ page.companionconfig", pageFile); }
        catch (Exception ex) when (IsMissingRoute(ex))
        {
            throw new NotSupportedException("This version of Companion doesn't accept pages from other apps. Import \"Timer+ page.companionconfig\" from the Companion files folder in Companion's Import / Export tab instead.", ex);
        }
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
