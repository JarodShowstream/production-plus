using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ProductionPlus;

/// <summary>
/// ProductionPlus.exe --agent: sits in the tray and lets Sentry+ see and launch the suite's apps on this PC.
///   GET  /api/agent                                  state (apps, receivers, link, vitals, recent events)
///   POST /api/agent/launch|stop?app=id               starts, or politely closes, an app from the suite list (never a path, never a kill)
///   POST /api/agent/autorestart?app=id&amp;on=1|0    restart after a crash
///   POST /api/agent/identify                         shows this PC's name on its screens
///   GET  /api/agent/recorder                         the fallback vMix recorder (schedule from Sentry+ on this PC): see Recorder.cs
/// POSTs need the header X-ProdPlus: 1, which a web page on another site can't send.
/// </summary>
public sealed class Agent : IAsyncDisposable
{
    public const int Port = 9089, BeaconPort = 9088;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Watch
    {
        public Process? Proc;
        public DateTime StopAsked;
        public readonly List<DateTime> Crashes = new();
        public bool GaveUp;
    }

    private readonly bool _local;                 // --local (tests): this PC only, nothing on the network
    private readonly string _boot = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, Watch> _watch = Suite.Apps.ToDictionary(a => a.Id, _ => new Watch());
    private readonly HashSet<string> _autoRestart = new();
    private readonly List<AgentEvent> _events = new();
    private readonly object _gate = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMilliseconds(900) };
    private readonly CancellationTokenSource _cts = new();
    private readonly VitalsReader _vitals = new();
    private WebApplication? _app;
    private Recorder? _recorder;
    private volatile AgentState? _state;
    private long _seq, _lastSent;
    private DateTime _lastSentAt;

    private static string ConfigPath => Path.Combine(Suite.DataDir, "agent.json");

    public Agent(bool local)
    {
        _local = local;
        try { if (File.Exists(ConfigPath)) foreach (var id in JsonSerializer.Deserialize<string[]>(File.ReadAllText(ConfigPath)) ?? Array.Empty<string>()) _autoRestart.Add(id); }
        catch { }
    }

    public async Task StartAsync()
    {
        _state = await Task.Run(Read);
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls($"http://{(_local ? "127.0.0.1" : "0.0.0.0")}:{Port}");
        b.Logging.ClearProviders();
        _app = b.Build();
        _app.Use(async (ctx, next) =>
        {
            // by IP or this PC's name only: stops a web page that points its own domain name at this PC
            var host = ctx.Request.Host.Host;
            if (!IPAddress.TryParse(host, out _) && host != "localhost" && !host.Split('.')[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) { ctx.Response.StatusCode = 403; return; }
            if (ctx.Request.Method != "GET" && ctx.Request.Headers["X-ProdPlus"] != "1") { ctx.Response.StatusCode = 403; return; }
            await next(ctx);
        });
        _app.MapGet("/api/agent", () => Results.Json(_state, Json));
        _app.MapPost("/api/agent/launch", (string app) => WithApp(app, Launch));
        _app.MapPost("/api/agent/stop", (string app) => WithApp(app, Stop));
        _app.MapPost("/api/agent/autorestart", (string app, int on) => WithApp(app, a => SetAutoRestart(a, on == 1)));
        _app.MapGet("/api/agent/recorder", () => Results.Json(_recorder?.State, Json));
        _app.MapPost("/api/agent/identify", () => { Application.Current.Dispatcher.BeginInvoke(IdentifyWindow.ShowAll); return Results.Json(new { ok = true, message = "Showing its name" }); });
        await _app.StartAsync();
        _recorder = new Recorder((kind, text) => Event("recorder", kind, text));   // --local: Suite.DataDir is already the test folder
        _ = Task.Run(WatchLoop);
        _ = Task.Run(BeaconLoop);
    }

    private static IResult WithApp(string id, Func<AppInfo, string> act)
    {
        var a = Suite.Apps.FirstOrDefault(x => x.Id == id);
        if (a == null) return Results.NotFound();
        try { return Results.Json(new { ok = true, message = act(a) }); }
        catch (Exception ex) { return Results.Json(new { ok = false, message = ex.Message }, statusCode: 500); }
    }

    private string Launch(AppInfo a)
    {
        using (var p = a.Running()) if (p != null) return a.Name + " is already running";
        if (!File.Exists(a.Path)) throw new InvalidOperationException(a.Name + " isn't installed on this PC");
        lock (_gate) { _watch[a.Id].GaveUp = false; _watch[a.Id].Crashes.Clear(); }
        Start(a);
        return "Started " + a.Name;
    }

    // --noactivate: never take keyboard focus from a running show
    private static void Start(AppInfo a) =>
        Process.Start(new ProcessStartInfo(a.Path, "--noactivate") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = true })?.Dispose();

    private string Stop(AppInfo a)
    {
        using var p = a.Running();
        if (p == null) return a.Name + " isn't running";
        lock (_gate) _watch[a.Id].StopAsked = DateTime.UtcNow;
        // no window: it's stuck (the suite apps never hide their window), so end it
        if (!p.CloseMainWindow()) { p.Kill(); p.WaitForExit(5000); return a.Name + " had no window (it was stuck), so it was ended"; }
        return p.WaitForExit(5000) ? "Closed " + a.Name : a.Name + " was asked to close but is still open. It may be showing a question on that PC.";
    }

    private string SetAutoRestart(AppInfo a, bool on)
    {
        lock (_gate)
        {
            if (on) _autoRestart.Add(a.Id); else _autoRestart.Remove(a.Id);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(_autoRestart));
        }
        return $"{a.Name}: restart after a crash is {(on ? "on" : "off")}";
    }

    private void Event(AppInfo a, string kind, string text) => Event(a.Id, kind, text);

    private void Event(string app, string kind, string text)
    {
        lock (_gate)
        {
            _events.Add(new AgentEvent(++_seq, DateTime.Now, app, kind, text));
            if (_events.Count > 50) _events.RemoveAt(0);
        }
    }

    // ------------------------------------------------------------ watching
    private async Task WatchLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { CheckExits(); CheckLauncher(); _state = Read(); } catch (Exception ex) { Debug.WriteLine(ex); }
            try { await Task.Delay(1500, _cts.Token); } catch { return; }
        }
    }

    private void CheckExits()
    {
        foreach (var a in Suite.Apps)
        {
            var w = _watch[a.Id];
            if (w.Proc == null)
            {
                w.Proc = a.Running();
                // holding the handle is what makes the exit code readable later
                if (w.Proc != null) try { _ = w.Proc.SafeHandle; } catch { }
                continue;
            }
            if (!w.Proc.HasExited) continue;
            int code = 0; try { code = w.Proc.ExitCode; } catch { }
            w.Proc.Dispose(); w.Proc = null;
            bool asked; lock (_gate) asked = (DateTime.UtcNow - w.StopAsked).TotalMinutes < 2;
            lock (_gate) w.StopAsked = default;
            if (asked) continue;
            if (code == 0) { Event(a, "exit", a.Name + " was closed on this PC"); continue; }

            Event(a, "crash", $"{a.Name} stopped unexpectedly (code {code:X})");
            bool restart; lock (_gate) restart = _autoRestart.Contains(a.Id) && !w.GaveUp;
            if (!restart) continue;
            w.Crashes.RemoveAll(t => (DateTime.UtcNow - t).TotalMinutes > 5);
            w.Crashes.Add(DateTime.UtcNow);
            if (w.Crashes.Count >= 3) { w.GaveUp = true; Event(a, "gaveup", $"{a.Name} crashed 3 times in 5 minutes, so it isn't being restarted"); continue; }
            try { Start(a); Event(a, "restarted", a.Name + " was restarted"); }
            catch (Exception ex) { Event(a, "gaveup", $"Couldn't restart {a.Name}: {ex.Message}"); }
        }
    }

    // ------------------------------------------------------------ rescue docked apps
    // Docked apps hide their own taskbar buttons while Production+ holds them. If Production+ goes away (closed or crashed)
    // while they keep running, put their buttons back so they can still be found and brought forward.
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string title);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList { void HrInit(); void AddTab(IntPtr h); void DeleteTab(IntPtr h); void ActivateTab(IntPtr h); void SetActiveAlt(IntPtr h); }
    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("56FDF344-FD6D-11d0-958A-006097C9A090")] private class TaskbarListClass { }
    private IntPtr _launcher;

    private void CheckLauncher()
    {
        var h = FindWindow(null, "Production+");
        if (h != IntPtr.Zero) { _launcher = h; return; }
        if (_launcher == IntPtr.Zero || IsWindow(_launcher)) return;
        _launcher = IntPtr.Zero;
        var wins = new List<IntPtr>();
        foreach (var a in Suite.Apps) { using var p = a.Running(); if (p != null && p.MainWindowHandle != IntPtr.Zero) wins.Add(p.MainWindowHandle); }
        if (wins.Count == 0) return;
        Application.Current?.Dispatcher.Invoke(() =>   // the taskbar object wants the UI (STA) thread
        {
            try { var tb = (ITaskbarList)new TaskbarListClass(); tb.HrInit(); foreach (var w in wins) tb.AddTab(w); } catch { }
        });
        Event("launcher", "info", "Production+ closed: the apps it held are on the taskbar again");
    }

    private AgentState Read()
    {
        var apps = Task.WhenAll(Suite.Apps.Select(ReadApp)).GetAwaiter().GetResult().ToList();
        List<AgentEvent> ev; lock (_gate) ev = _events.ToList();
        return new AgentState(Environment.MachineName, Updater.Current.ToString(3), _boot, apps, ReadLink(), _vitals.Read(), ev);
    }

    private async Task<AppState> ReadApp(AppInfo a)
    {
        int pid = 0; using (var p = a.Running()) if (p != null) pid = p.Id;
        bool auto; lock (_gate) auto = _autoRestart.Contains(a.Id);
        int port = a.CurrentPort();
        int? rx = null; List<FeedState>? feeds = null; PptState? ppt = null;
        if (pid != 0 && port != 0)
            try
            {
                using var d = JsonDocument.Parse(await _http.GetStringAsync($"http://127.0.0.1:{port}/api/state"));
                if (d.RootElement.TryGetProperty("receivers", out var r)) rx = r.GetInt32();
                if (d.RootElement.TryGetProperty("feeds", out var f)) feeds = f.Deserialize<List<FeedState>>(Json);
                if (a.Id == "ppt" && d.RootElement.TryGetProperty("ppt", out var pp)) ppt = pp.Deserialize<PptState>(Json);
            }
            catch { }      // an older version, or its remote is off: receivers unknown
        return new AppState(a.Id, File.Exists(a.Path), pid != 0, pid, rx, feeds, port, auto, ppt);
    }

    /// <summary>The adapter that carries the default route, or else the fastest one that is up.</summary>
    private LinkState? ReadLink()
    {
        var up = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up
            && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            && n.GetIPProperties().UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork)).ToList();
        var n = up.OrderByDescending(x => x.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                  .ThenByDescending(x => x.Speed).FirstOrDefault();
        if (n == null) return null;
        long sent = n.GetIPStatistics().BytesSent; var now = DateTime.UtcNow;
        double secs = (now - _lastSentAt).TotalSeconds, mbps = secs is > 0.2 and < 30 && sent >= _lastSent ? (sent - _lastSent) * 8 / secs / 1e6 : 0;
        _lastSent = sent; _lastSentAt = now;
        return new LinkState(n.Name, n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211, n.Speed / 1_000_000, Math.Round(mbps, 1), n.GetPhysicalAddress().ToString());
    }

    // ------------------------------------------------------------ beacon
    private async Task BeaconLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var msg = JsonSerializer.SerializeToUtf8Bytes(new Beacon(1, Environment.MachineName, Port, Updater.Current.ToString(3), _state?.Link?.Mac), Json);
                if (_local) { using var u = new UdpClient(); await u.SendAsync(msg, new IPEndPoint(IPAddress.Loopback, BeaconPort)); }
                else
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork))
                            try
                            {
                                byte[] ip = ua.Address.GetAddressBytes(), mask = ua.IPv4Mask.GetAddressBytes();
                                var bc = new IPAddress(ip.Select((x, i) => (byte)(x | ~mask[i])).ToArray());
                                using var u = new UdpClient(new IPEndPoint(ua.Address, 0)) { EnableBroadcast = true };
                                await u.SendAsync(msg, new IPEndPoint(bc, BeaconPort));
                            }
                            catch (SocketException) { }
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
            try { await Task.Delay(2000, _cts.Token); } catch { return; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_recorder != null) await _recorder.DisposeAsync();
        if (_app != null) { try { using var c = new CancellationTokenSource(1500); await _app.StopAsync(c.Token); } catch { } await _app.DisposeAsync(); }
    }
}

/// <summary>CPU, RAM, GPU and free disk, without admin rights.</summary>
public sealed class VitalsReader
{
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [StructLayout(LayoutKind.Sequential)] private struct MemStatus { public uint Length, Load; public ulong Total, Avail, TotalPage, AvailPage, TotalVirt, AvailVirt, AvailExt; }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemStatus m);

    private long _idle, _total;
    private Dictionary<string, CounterSample> _gpu = new();
    private bool _gpuOk = true;

    public Vitals Read()
    {
        GetSystemTimes(out long idle, out long kernel, out long user);
        long total = kernel + user;                            // kernel time includes idle time
        double cpu = _total > 0 && total > _total ? 100.0 * (1 - (double)(idle - _idle) / (total - _total)) : 0;
        _idle = idle; _total = total;
        var m = new MemStatus { Length = (uint)Marshal.SizeOf<MemStatus>() };
        GlobalMemoryStatusEx(ref m);
        double disk = 0; try { disk = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!).AvailableFreeSpace / 1e9; } catch { }
        return new Vitals(Math.Round(Math.Clamp(cpu, 0, 100)), Math.Round((m.Total - m.Avail) / 1073741824.0, 1), Math.Round(m.Total / 1073741824.0, 1), Gpu(), Math.Round(disk));
    }

    /// <summary>Busiest GPU engine, as Task Manager shows it: the processes' shares of each engine added up.</summary>
    private double? Gpu()
    {
        if (!_gpuOk) return null;
        try
        {
            var data = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
            if (data == null) return null;
            var now = new Dictionary<string, CounterSample>(); var engines = new Dictionary<string, double>();
            foreach (InstanceData i in data.Values)
            {
                now[i.InstanceName] = i.Sample;
                if (!_gpu.TryGetValue(i.InstanceName, out var old)) continue;
                int at = i.InstanceName.IndexOf("_luid", StringComparison.Ordinal);      // pid_123_luid_…_phys_0_eng_0_engtype_3D
                string engine = at > 0 ? i.InstanceName[at..] : i.InstanceName;
                engines[engine] = engines.GetValueOrDefault(engine) + CounterSample.Calculate(old, i.Sample);
            }
            _gpu = now;
            return engines.Count == 0 ? 0 : Math.Round(Math.Clamp(engines.Values.Max(), 0, 100));
        }
        catch { _gpuOk = false; return null; }
    }
}
