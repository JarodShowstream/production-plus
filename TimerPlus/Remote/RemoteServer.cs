using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TimerPlus.Remote;

/// <summary>
/// Control surface for Companion (Production+ module), the web remote and anything that can send HTTP.
///   WebSocket  ws://host:9093/ws   send {"t":"timer","cmd":"start"} …   receive {"t":"timer", …} on every visible change
///   Added timers: {"t":"custom","id":"t1","cmd":"start"}; id can also be the timer's name. /api/custom/start?id=Break
///   HTTP       GET /api/timer/start · /api/timer/set?time=5:00 · /api/timer/adjust?seconds=-60 · /api/state
/// </summary>
public sealed class RemoteServer : IAsyncDisposable
{
    private readonly ClockEngine _engine;
    private readonly Func<string, bool?, bool> _setClockEnabled;   // kind, on (null = toggle) → ok
    private readonly Func<IReadOnlyDictionary<string, bool>> _enabled;
    private readonly int _port;
    private WebApplication? _app;
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();
    private volatile string _state = "{}";
    private long _stateVer;
    private static readonly string Html = Load("remote.html");

    public int ClientCount => _clients.Count;
    public int Port => _port;
    public Func<IEnumerable<(string name, int receivers)>>? Feeds;

    /// <summary>The state plus receiver counts (only over HTTP, so they don't wake WebSocket clients).</summary>
    private string StateWithFeeds()
    {
        var n = System.Text.Json.Nodes.JsonNode.Parse(_state)!.AsObject();
        var f = Feeds?.Invoke().ToList() ?? new();
        n["receivers"] = f.Sum(x => x.receivers);
        n["feeds"] = JsonSerializer.SerializeToNode(f.Select(x => new { x.name, x.receivers, health = Showstream.Ndi.FeedMeter.Read(x.name) }), JsonSerializerOptions.Web);
        return n.ToJsonString();
    }

    private sealed class Client
    {
        public required WebSocket Ws;
        public readonly SemaphoreSlim Signal = new(0, 1);
        public long Sent = -1;
        public void Wake() { try { if (Signal.CurrentCount == 0) Signal.Release(); } catch (SemaphoreFullException) { } }
    }

    public RemoteServer(ClockEngine engine, int port, Func<string, bool?, bool> setClockEnabled, Func<IReadOnlyDictionary<string, bool>> enabled)
    {
        _engine = engine; _port = port; _setClockEnabled = setClockEnabled; _enabled = enabled;
        Refresh();
    }

    /// <summary>Re-evaluate the state; clients are only woken when it actually changed.</summary>
    public void Refresh()
    {
        string s;
        try { s = _engine.StateJson(ClockEngine.Now + 0.002, _enabled()); } catch { return; }
        if (s == _state) return;
        _state = s;
        Interlocked.Increment(ref _stateVer);
        foreach (var c in _clients.Values) c.Wake();
    }

    public async Task StartAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls($"http://0.0.0.0:{_port}");
        b.Logging.ClearProviders();
        _app = b.Build();
        _app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        _app.MapGet("/", () => Results.Content(Html, "text/html; charset=utf-8"));
        _app.MapGet("/api/state", () => Results.Content(StateWithFeeds(), "application/json"));
        _app.MapGet("/api/{target}/{cmd}", (string target, string cmd, HttpContext ctx) =>
        {
            var args = ctx.Request.Query.ToDictionary(q => q.Key, q => (object?)q.Value.ToString());
            args["t"] = target; args["cmd"] = cmd;
            bool ok = Handle(JsonSerializer.Serialize(args));
            return ok ? Results.Content(_state, "application/json") : Results.BadRequest(new { error = $"unknown or invalid: {target}/{cmd}" });
        });
        _app.Map("/ws", HandleWs);
        await _app.StartAsync();
    }

    private async Task HandleWs(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid();
        var client = new Client { Ws = ws };
        _clients[id] = client;
        var cts = new CancellationTokenSource();
        var sender = Task.Run(() => SendLoop(client, cts.Token));
        client.Wake();
        try
        {
            var buf = new byte[8192];
            while (ws.State == WebSocketState.Open)
            {
                var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, ctx.RequestAborted);
                    if (r.MessageType == WebSocketMessageType.Close) goto done;
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Text) Handle(Encoding.UTF8.GetString(ms.ToArray()));
            }
        done:;
        }
        catch { }
        finally
        {
            _clients.TryRemove(id, out _);
            cts.Cancel(); client.Wake();
            try { await sender; } catch { }
        }
    }

    private async Task SendLoop(Client c, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && c.Ws.State == WebSocketState.Open)
            {
                await c.Signal.WaitAsync(ct);
                long v = Interlocked.Read(ref _stateVer);
                if (v == c.Sent) continue;
                c.Sent = v;
                await c.Ws.SendAsync(Encoding.UTF8.GetBytes(_state), WebSocketMessageType.Text, true, ct);
            }
        }
        catch { }
    }

    /// <summary>Runs one command. Shared by WebSocket and HTTP.</summary>
    public bool Handle(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string S(string n) => r.TryGetProperty(n, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
            double Seconds()
            {
                // "seconds": 90 | "minutes": 1.5 | "time": "1:30" / "5" (minutes) / "90s"
                if (double.TryParse(S("seconds"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)) return s;
                if (double.TryParse(S("minutes"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m)) return m * 60;
                string t = S("time");
                bool neg = t.StartsWith('-');
                if (ClockEngine.TryParseDuration(neg ? t[1..] : t.TrimStart('+'), out var d)) return neg ? -d : d;
                return double.NaN;
            }
            string target = S("t"), cmd = S("cmd").ToLowerInvariant();
            bool ok = true;
            switch (target)
            {
                case "timer":
                    switch (cmd)
                    {
                        case "start": _engine.TimerStart(); break;
                        case "pause": _engine.TimerPause(); break;
                        case "toggle": _engine.TimerToggle(); break;
                        case "stop": _engine.TimerStop(); break;
                        case "reset": _engine.TimerReset(); break;
                        case "set": { var s = Seconds(); if (double.IsNaN(s) || s < 0) return false; _engine.TimerSet(s); break; }
                        case "setstart": { var s = Seconds(); if (double.IsNaN(s) || s < 0) return false; _engine.TimerSet(s); _engine.TimerStart(); break; }
                        case "adjust": { var s = Seconds(); if (double.IsNaN(s)) return false; _engine.TimerAdjust(s); break; }
                        default: ok = false; break;
                    }
                    break;
                // "countup" and "totime" are how Companion has always named the two timers Timer+ starts with
                case "countup": case "totime": case "custom":
                {
                    var id = _engine.IdOf(target, S("id"));
                    ok = id != null && cmd switch
                    {
                        "start" => _engine.Start(id),
                        "pause" => _engine.Pause(id),
                        "toggle" => _engine.Toggle(id),
                        "reset" => _engine.Reset(id),
                        "stop" => _engine.Stop(id),
                        "target" => _engine.SetTarget(id, S("time")),
                        "set" => Seconds() is >= 0 and var s && _engine.Set(id, s),
                        "adjust" => Seconds() is var s && !double.IsNaN(s) && _engine.Adjust(id, s),
                        _ => false
                    };
                    break;
                }
                case "clock":
                {
                    string kind = S("kind");
                    string on = S("on").ToLowerInvariant();
                    bool? want = on is "true" or "1" or "on" ? true : on is "false" or "0" or "off" ? false : null;
                    ok = _setClockEnabled(kind, want);
                    break;
                }
                case "state": break;
                default: ok = false; break;
            }
            Refresh();
            return ok;
        }
        catch { return false; }
    }

    private static string Load(string name)
    {
        using var s = typeof(RemoteServer).Assembly.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app != null) { try { using var cts = new CancellationTokenSource(2000); await _app.StopAsync(cts.Token); } catch { } await _app.DisposeAsync(); }
    }
}
