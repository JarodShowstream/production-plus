using System.Net.Http;
using System.Net.Sockets;

namespace PtzPlus;

/// <summary>One picture control a camera really has. Affects says which part of the picture it moves: exposure, contrast, red, blue or saturation.</summary>
public sealed record Knob(string Id, string Label, string Affects, int Min, int Max, int Step);

/// <summary>A camera's picture settings. Each brand lists only the controls it has; the matcher works out how each one moves the picture.</summary>
public interface ICamera : IDisposable
{
    IReadOnlyList<Knob> Knobs { get; }
    /// <summary>Locks the camera so it can be matched: white balance off auto, exposure compensation on. Shutter is never touched.</summary>
    Task Prepare();
    Task<Dictionary<string, int>> Read();
    Task Set(Knob k, int value);
    /// <summary>The white balance mode, so Undo can put back what Prepare changed.</summary>
    Task<string?> Mode();
    Task SetMode(string mode);
}

/// <summary>
/// Canon CR-N series over Canon's XC protocol (plain HTTP, the way the Companion canon-ptz module talks to it):
///   GET /-wvhttp-01-/control.cgi?c.1.wb.shift.rgain=10      GET /-wvhttp-01-/info.cgi  (lines like "c.1.wb:=kelvin")
/// Names and ranges are the ones the canon-ptz module uses for the CR-N300. Canon has no saturation or contrast here,
/// so a Canon makes the best reference camera.
/// </summary>
public sealed class CanonCamera : ICamera
{
    readonly HttpClient _http;
    public CanonCamera(string host, int port)
    {
        _http = new HttpClient { BaseAddress = new Uri($"http://{host}:{(port > 0 ? port : 80)}/-wvhttp-01-/"), Timeout = TimeSpan.FromSeconds(3) };
    }

    public IReadOnlyList<Knob> Knobs { get; } = new[]
    {
        new Knob("c.1.ae.brightness", "Exposure", "exposure", -8, 8, 2),
        new Knob("c.1.blacklevel", "Black level", "contrast", -50, 50, 1),
        new Knob("c.1.wb.shift.rgain", "Red", "red", -50, 50, 1),
        new Knob("c.1.wb.shift.bgain", "Blue", "blue", -50, 50, 1),
    };

    public async Task Prepare()
    {
        var info = await Info();
        // auto white balance keeps drifting, so fix it at what it is now; a fixed mode the user chose is left alone
        if (info.GetValueOrDefault("c.1.wb") is "auto" or null) await Send("c.1.wb=kelvin");
    }

    public async Task<Dictionary<string, int>> Read()
    {
        var info = await Info();
        var d = new Dictionary<string, int>();
        foreach (var k in Knobs) if (info.TryGetValue(k.Id, out var v) && int.TryParse(v, out int n)) d[k.Id] = n;
        return d;
    }

    public Task Set(Knob k, int value) => Send($"{k.Id}={value}");
    public async Task<string?> Mode() => (await Info()).GetValueOrDefault("c.1.wb");
    public Task SetMode(string mode) => Send("c.1.wb=" + Uri.EscapeDataString(mode));

    async Task Send(string q) { using var r = await _http.GetAsync("control.cgi?" + q); r.EnsureSuccessStatusCode(); }

    async Task<Dictionary<string, string>> Info()
    {
        var text = await _http.GetStringAsync("info.cgi");
        var d = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
        {
            int i = line.IndexOf('=');
            if (i > 0) d[line[..i].Trim().TrimEnd(':')] = line[(i + 1)..].Trim();
        }
        return d;
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// VISCA cameras: the Fomako K20NS (raw VISCA over TCP, port 5678 per its manual) and the BirdDog P200 (Sony VISCA over IP, UDP 52381).
/// Byte strings are the common Sony/PTZOptics ones.
/// shortcut: not yet checked on a real Fomako or BirdDog (contrast especially is a PTZOptics extension); confirm on the first real camera and fix the table here.
/// </summary>
public sealed class ViscaCamera : ICamera
{
    readonly string _host; readonly int _port; readonly bool _udp;
    readonly SemaphoreSlim _one = new(1, 1);
    TcpClient? _tcp; UdpClient? _u; uint _seq;

    public ViscaCamera(string host, int port, bool udp) { _host = host; _udp = udp; _port = port > 0 ? port : udp ? 52381 : 5678; }

    // id = the VISCA register; "Affects" is what it moves in the picture
    public IReadOnlyList<Knob> Knobs { get; } = new[]
    {
        new Knob("4E", "Exposure", "exposure", 0, 14, 1),     // exposure compensation, 7 = none
        new Knob("A2", "Contrast", "contrast", 0, 14, 1),
        new Knob("43", "Red", "red", 0, 255, 1),
        new Knob("44", "Blue", "blue", 0, 255, 1),
        new Knob("49", "Saturation", "saturation", 0, 14, 1),
    };

    public async Task Prepare()
    {
        await Command(0x81, 0x01, 0x04, 0x35, 0x05, 0xFF);   // white balance: manual (red/blue gains only work in manual)
        await Command(0x81, 0x01, 0x04, 0x3E, 0x02, 0xFF);   // exposure compensation on
    }

    public async Task<Dictionary<string, int>> Read()
    {
        var d = new Dictionary<string, int>();
        foreach (var k in Knobs)
        {
            var r = await Exchange(new byte[] { 0x81, 0x09, 0x04, Convert.ToByte(k.Id, 16), 0xFF }, inquiry: true);
            if (ParseValue(r) is int v) d[k.Id] = v;
        }
        return d;
    }

    public Task Set(Knob k, int value)
    {
        value = Math.Clamp(value, k.Min, k.Max);
        return Command(0x81, 0x01, 0x04, Convert.ToByte(k.Id, 16), 0x00, 0x00, (byte)((value >> 4) & 0xF), (byte)(value & 0xF), 0xFF);
    }

    public async Task<string?> Mode() => ParseValue(await Exchange(new byte[] { 0x81, 0x09, 0x04, 0x35, 0xFF }, inquiry: true))?.ToString();
    public Task SetMode(string mode) => Command(0x81, 0x01, 0x04, 0x35, (byte)(int.Parse(mode) & 0xF), 0xFF);

    /// <summary>A VISCA value reply "90 50 0p 0q .. FF": the low nibbles after 50, joined.</summary>
    public static int? ParseValue(byte[]? r)
    {
        if (r == null) return null;
        int i = Array.IndexOf(r, (byte)0x50);
        if (i < 0) return null;
        int v = 0, n = 0;
        for (int j = i + 1; j < r.Length && r[j] != 0xFF; j++, n++) v = (v << 4) | (r[j] & 0xF);
        return n > 0 ? v : null;
    }

    async Task Command(params byte[] b)
    {
        var r = await Exchange(b, inquiry: false);
        if (r != null && r.Length >= 2 && (r[1] & 0xF0) == 0x60) throw new InvalidOperationException($"the camera refused VISCA {BitConverter.ToString(b)} (error {r[2]:X2})");
    }

    /// <summary>Sends one message and returns the final reply (completion, error or inquiry answer); acks are skipped.</summary>
    async Task<byte[]?> Exchange(byte[] msg, bool inquiry)
    {
        await _one.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(1500);
            if (_udp)
            {
                _u ??= new UdpClient(_host, _port);
                var pkt = new byte[8 + msg.Length];
                pkt[0] = 0x01; pkt[1] = (byte)(inquiry ? 0x10 : 0x00); pkt[2] = 0; pkt[3] = (byte)msg.Length;
                uint s = ++_seq; pkt[4] = (byte)(s >> 24); pkt[5] = (byte)(s >> 16); pkt[6] = (byte)(s >> 8); pkt[7] = (byte)s;
                msg.CopyTo(pkt, 8);
                await _u.SendAsync(pkt, cts.Token);
                while (true)
                {
                    var r = (await _u.ReceiveAsync(cts.Token)).Buffer;
                    var body = r.Length > 8 && r[0] == 0x01 ? r[8..] : r;
                    if (body.Length >= 2 && (body[1] & 0xF0) != 0x40) return body;   // not just an ack
                }
            }
            if (_tcp is not { Connected: true }) { _tcp?.Dispose(); _tcp = new TcpClient(); await _tcp.ConnectAsync(_host, _port, cts.Token); }
            var ns = _tcp.GetStream();
            await ns.WriteAsync(msg, cts.Token);
            var buf = new List<byte>(); var one = new byte[1];
            while (true)
            {
                if (await ns.ReadAsync(one, cts.Token) == 0) throw new IOException("the camera closed the connection");
                buf.Add(one[0]);
                if (one[0] != 0xFF) continue;
                var body = buf.ToArray(); buf.Clear();
                if (body.Length >= 2 && (body[1] & 0xF0) != 0x40) return body;
            }
        }
        catch { _tcp?.Dispose(); _tcp = null; throw; }
        finally { _one.Release(); }
    }

    public void Dispose() { _tcp?.Dispose(); _u?.Dispose(); }
}
