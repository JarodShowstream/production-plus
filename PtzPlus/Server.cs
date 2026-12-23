using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace PtzPlus;

/// <summary>
/// The control page, Companion and anything that speaks HTTP:
///   WebSocket  ws://host:9096/ws    send {"cmd":"match","id":"c1a2b3"}   receive the full state (at most 10 a second)
///   HTTP       POST /api/cmd (same JSON) · GET /api/cmd?cmd=match · GET /api/state · GET /api/picture/{camera id} (a small .bmp)
/// </summary>
public sealed class Server
{
    readonly Rig _rig;
    readonly ConcurrentDictionary<Guid, Client> _clients = new();
    WebApplication? _app;
    static readonly string Html = new StreamReader(typeof(Server).Assembly.GetManifestResourceStream("control.html")!).ReadToEnd();
    public int Port { get; }
    public int ClientCount => _clients.Count;

    sealed class Client { public required WebSocket Ws; public readonly SemaphoreSlim Wake = new(0, 1); }

    public Server(Rig rig, int port)
    {
        _rig = rig; Port = port;
        rig.Changed += () => { foreach (var c in _clients.Values) if (c.Wake.CurrentCount == 0) try { c.Wake.Release(); } catch (SemaphoreFullException) { } };
    }

    public async Task StartAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls($"http://0.0.0.0:{Port}");
        b.Logging.ClearProviders();
        _app = b.Build();
        _app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        _app.MapGet("/", () => Results.Content(Html, "text/html; charset=utf-8"));
        _app.MapGet("/api/picture/{id}", (string id) => _rig.Picture(id, out var bmp) == null ? Results.File(bmp!, "image/bmp") : Results.NotFound());
        _app.MapGet("/api/state", () => Results.Content(_rig.StateJson(), "application/json"));
        _app.MapPost("/api/cmd", async (HttpContext ctx) =>
        {
            JsonObject? c;
            try { c = (await JsonNode.ParseAsync(ctx.Request.Body)) as JsonObject; } catch { c = null; }
            return Reply(c == null ? "send a JSON object" : _rig.Do(c));
        });
        _app.MapGet("/api/cmd", (HttpContext ctx) =>
        {
            var c = new JsonObject();
            foreach (var q in ctx.Request.Query) c[q.Key] = q.Value.ToString();
            return Reply(_rig.Do(c));
        });
        _app.Map("/ws", HandleWs);
        await _app.StartAsync();
    }

    IResult Reply(string? err) => err == null ? Results.Content(_rig.StateJson(), "application/json") : Results.BadRequest(new { error = err });

    async Task HandleWs(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid();
        var me = new Client { Ws = ws };
        _clients[id] = me;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var sender = Task.Run(async () =>
        {
            string last = "";
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var s = _rig.StateJson();
                    if (s != last) { last = s; await ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, cts.Token); }
                    await me.Wake.WaitAsync(cts.Token);
                    await Task.Delay(100, cts.Token);   // about 10 updates a second
                }
            }
            catch { }
        });
        try
        {
            var buf = new byte[16384];
            while (ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, ctx.RequestAborted);
                    if (r.MessageType == WebSocketMessageType.Close) goto done;
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                try { if (JsonNode.Parse(ms.ToArray()) is JsonObject c) _rig.Do(c); } catch { }
            }
        done:;
        }
        catch { }
        finally { _clients.TryRemove(id, out _); cts.Cancel(); try { await sender; } catch { } }
    }
}
