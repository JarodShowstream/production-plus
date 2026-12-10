using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PptNdi.Outputs;
using PptNdi.Ppt;

namespace PptNdi.Remote;

public sealed record FeedInfo(string name, int receivers)
{
    public Showstream.Ndi.FeedHealth? health => Showstream.Ndi.FeedMeter.Read(name);
}

/// <summary>HTTP + WebSocket remote for the notes output. Open http://&lt;this-pc&gt;:port on a phone/tablet.</summary>
public sealed class RemoteServer : IAsyncDisposable
{
    private readonly NotesOutput? _notes;      // null when both notes feeds are off
    private readonly PptNdi.Ppt.PptMonitor _monitor;
    private readonly IAppHost? _host;
    private long _appVer, _statusVer, _lastHostVer = -1;
    private string _lastStatus = "";
    private Timer? _hostTimer;
    private readonly int _port;
    private WebApplication? _app;
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();
    private volatile byte[]? _thumb;
    private long _thumbVer, _stateVer;
    private volatile string _stateJson = "{}";
    private static readonly string Html = LoadHtml();
    private static readonly byte[] Icon = LoadIcon();

    public int ClientCount => _clients.Count;
    public int Port => _port;
    public Func<List<FeedInfo>>? Feeds;

    private sealed class Client
    {
        public required WebSocket Ws;
        public bool Lite;   // control-only client (Companion): no thumbnails, state at most 10×/s
        public readonly SemaphoreSlim Signal = new(0, 1);
        public long SentThumb = -1, SentState = -1, SentApp = -1, SentStatus = -1;
        public void Wake() { try { if (Signal.CurrentCount == 0) Signal.Release(); } catch (SemaphoreFullException) { } }
    }

    public RemoteServer(NotesOutput? notes, PptNdi.Ppt.PptMonitor monitor, int port, IAppHost? host = null)
    {
        _notes = notes; _monitor = monitor; _port = port; _host = host;
        if (_host != null) _hostTimer = new Timer(_ => PollHost(), null, 0, 300);
        if (_notes == null) return;
        _notes.StatusChanged += OnStatus;
        _notes.ThumbnailReady += t => { _thumb = t; Interlocked.Increment(ref _thumbVer); WakeAll(); };
        OnStatus(_notes.Status);
    }

    private void OnStatus(NotesStatus s)
    {
        _stateJson = JsonSerializer.Serialize(new
        {
            t = "state", scroll = s.Scroll, max = s.MaxScroll, viewH = s.ViewHeight, contentH = s.ContentHeight,
            font = s.FontSize, playing = s.AutoPlaying, speed = s.AutoSpeed, slide = s.Slide, count = s.SlideCount,
            outW = s.OutW, outH = s.OutH, hasNotes = s.HasNotes, prompterOn = s.PrompterOn, flipH = s.FlipH, flipV = s.FlipV, pMargin = s.PrompterMargin,
            voiceOn = s.VoiceOn, wordMode = s.WordMode, voiceText = s.VoiceText, followWord = s.FollowWord, followTotal = s.FollowTotal, speaking = s.VoiceSpeaking, wpm = Math.Round(s.VoiceWpm), level = Math.Round(s.VoiceLevel, 1)
        });
        Interlocked.Increment(ref _stateVer);
        WakeAll();
    }

    private void PollHost()
    {
        var h = _host;
        if (h == null) return;
        try
        {
            bool wake = false;
            long hv = h.AppVersion;
            if (hv != _lastHostVer) { _lastHostVer = hv; Interlocked.Increment(ref _appVer); wake = true; }
            var st = h.StatusJson;
            if (st != _lastStatus) { _lastStatus = st; Interlocked.Increment(ref _statusVer); wake = true; }
            if (wake) WakeAll();
        }
        catch { }
    }

    private void WakeAll() { foreach (var c in _clients.Values) c.Wake(); }

    // the notes preview is a full-size JPEG per redraw: only make it while a full (non-lite) remote page is open
    private void WantThumbs() { if (_notes != null) _notes.ThumbnailWanted = _clients.Values.Any(c => !c.Lite); }

    public async Task StartAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls($"http://0.0.0.0:{_port}");
        b.Logging.ClearProviders();
        _app = b.Build();
        _app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        _app.MapGet("/", () => Results.Content(Html, "text/html; charset=utf-8"));
        _app.MapGet("/icon.png", () => Results.Bytes(Icon, "image/png"));
        _app.MapGet("/api/state", State);
        _app.MapGet("/api/ppt/files", () => Results.Json(new { folderSet = DeckConfig.Current.Folder.Length > 0, needKey = DeckConfig.Current.NeedsKey,
            files = DeckConfig.Current.Files().Select(f => new { id = f.Id, name = f.Name, dir = f.Dir, modified = f.Modified }) }));
        // (Delegate): without it these bind as a plain RequestDelegate, which throws the IResult away and always answers an empty 200
        _app.MapPost("/api/ppt/open", (Delegate)((HttpContext c) => Deck(c, (show, discard) =>
        {
            var path = DeckConfig.Current.PathOf(c.Request.Query["file"].ToString());
            return path == null ? Task.FromResult(new DeckResult(false, "That file isn't in the show folder")) : _monitor.OpenDeck(path, show, discard);
        })));
        _app.MapPost("/api/ppt/close", (Delegate)((HttpContext c) => Deck(c, _monitor.CloseDecks)));
        _app.Map("/ws", HandleWs);
        await _app.StartAsync();
    }

    private IResult State()
    {
        var s = _monitor.Snapshot;
        var feeds = Feeds?.Invoke() ?? new();
        return Results.Json(new { receivers = feeds.Sum(f => f.receivers), feeds,
            ppt = new { running = s.Running, inShow = s.InShow, ended = s.ShowEnded, file = Path.GetFileName(s.Presentation), slide = s.SlideIndex, count = s.SlideCount } });
    }

    private readonly SemaphoreSlim _deckGate = new(1, 1);

    /// <summary>Open/close a deck. The X-ProdPlus header can't be sent by another website, so a page someone visits can't trigger this.</summary>
    private async Task<IResult> Deck(HttpContext c, Func<bool, bool, Task<DeckResult>> act)
    {
        if (c.Request.Headers["X-ProdPlus"] != "1") return Results.StatusCode(403);
        if (!await _deckGate.WaitAsync(0)) return Results.Json(new DeckResult(false, "Still busy with the last request"), statusCode: 409);
        try
        {
            if (!DeckConfig.Current.KeyOk(Uri.UnescapeDataString(c.Request.Headers["X-Deck-Key"].ToString())))
            {
                if (c.Request.Headers.ContainsKey("X-Deck-Key")) await Task.Delay(1000);   // one guess a second
                return Results.Json(new DeckResult(false, "Wrong or missing key", "key"), statusCode: 401);
            }
            var r = await act(c.Request.Query["show"] == "1", c.Request.Query["discard"] == "1");
            return Results.Json(r, statusCode: r.Ok ? 200 : 409);
        }
        finally { _deckGate.Release(); }
    }

    private async Task HandleWs(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid();
        var client = new Client { Ws = ws, Lite = ctx.Request.Query["lite"] == "1" };
        _clients[id] = client;
        WantThumbs();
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
            WantThumbs();
            cts.Cancel();
            client.Wake();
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
                long sv = Interlocked.Read(ref _stateVer);
                if (sv != c.SentState)
                {
                    c.SentState = sv;
                    await c.Ws.SendAsync(Encoding.UTF8.GetBytes(_stateJson), WebSocketMessageType.Text, true, ct);
                    if (c.Lite) { await Task.Delay(100, ct); c.Wake(); }
                }
                if (c.Lite) continue;
                if (_host != null)
                {
                    long av = Interlocked.Read(ref _appVer);
                    if (av != c.SentApp) { c.SentApp = av; await c.Ws.SendAsync(Encoding.UTF8.GetBytes(_host.AppJson), WebSocketMessageType.Text, true, ct); }
                    long stv = Interlocked.Read(ref _statusVer);
                    if (stv != c.SentStatus) { c.SentStatus = stv; await c.Ws.SendAsync(Encoding.UTF8.GetBytes(_lastStatus), WebSocketMessageType.Text, true, ct); }
                }
                long tv = Interlocked.Read(ref _thumbVer);
                var thumb = _thumb;
                if (tv != c.SentThumb && thumb != null)
                {
                    c.SentThumb = tv;
                    await c.Ws.SendAsync(thumb, WebSocketMessageType.Binary, true, ct);
                }
            }
        }
        catch { }
    }

    private void Handle(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            double D(string n) => r.TryGetProperty(n, out var v) ? v.GetDouble() : 0;
            switch (r.GetProperty("t").GetString())
            {
                case "scrollBy": _notes?.ScrollBy(D("dy"), r.TryGetProperty("immediate", out var im) && im.GetBoolean()); break;
                case "scrollFrac": _notes?.ScrollFraction(Math.Clamp(D("f"), 0, 1)); break;
                case "page": _notes?.Page(Math.Sign(D("dir"))); break;
                case "line": _notes?.Line(Math.Sign(D("dir"))); break;
                case "top": _notes?.Top(); break;
                case "bottom": _notes?.Bottom(); break;
                case "font": _notes?.SetFontSize(D("size")); break;
                case "fontStep": _notes?.FontStep(Math.Sign(D("dir"))); break;
                case "set":
                    _host?.SetValues(r.GetProperty("values").Clone(), r.TryGetProperty("restart", out var rs) && rs.GetBoolean());
                    break;
                case "slide": _monitor.RequestSlideMove(Math.Sign(D("dir"))); break;
                case "prompter":
                    _notes?.SetPrompter(r.TryGetProperty("flipH", out var fh) ? fh.GetBoolean() : null,
                                       r.TryGetProperty("flipV", out var fv) ? fv.GetBoolean() : null,
                                       r.TryGetProperty("margin", out var pm) ? pm.GetDouble() : null);
                    break;
                case "auto":
                    _notes?.SetAuto(r.TryGetProperty("playing", out var p) ? p.GetBoolean() : null,
                                   r.TryGetProperty("speed", out var s) ? s.GetDouble() : null);
                    break;
            }
        }
        catch { }
    }

    /// <summary>LAN IPv4 addresses, real (gateway-backed) adapters first.</summary>
    public static List<string> LocalIps()
    {
        var list = new List<(string ip, int rank)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = ni.GetIPProperties();
            int rank = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) ? 0 : 1;
            foreach (var a in props.UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address)
                    && !a.Address.ToString().StartsWith("169.254."))
                    list.Add((a.Address.ToString(), rank));
        }
        var ips = list.OrderBy(x => x.rank).Select(x => x.ip).Distinct().ToList();
        ips.Add("localhost");
        return ips;
    }

    private static byte[] LoadIcon()
    {
        using var s = typeof(RemoteServer).Assembly.GetManifestResourceStream("icon.png")!;
        using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
    }

    private static string LoadHtml()
    {
        using var s = typeof(RemoteServer).Assembly.GetManifestResourceStream("remote.html")!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        if (_notes != null) _notes.StatusChanged -= OnStatus;
        _hostTimer?.Dispose();
        if (_app != null) { try { using var cts = new CancellationTokenSource(2000); await _app.StopAsync(cts.Token); } catch { } await _app.DisposeAsync(); }
    }
}
