using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ProductionPlus;

/// <summary>A vMix PC the recorder looks after. Host is "ip" or "ip:port" (vMix's web controller, port 8088 by default).</summary>
public sealed class RecorderTarget
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public bool Record { get; set; } = true;
    public bool MultiCorder { get; set; }
}

/// <summary>A show time from the agenda (recording starts the lead time before it), or an exact record time added by hand.</summary>
public sealed class RecorderStart
{
    public DateTime At { get; set; }
    public string Label { get; set; } = "";
    public bool Exact { get; set; }
    public DateTime RecordAt(int leadMinutes) => Exact ? At : At.AddMinutes(-leadMinutes);
}

/// <summary>recorder.json, written by Sentry+ and read by the agent on the same PC.</summary>
public sealed class RecorderConfig
{
    public bool Armed { get; set; } = true;
    public int LeadMinutes { get; set; } = 10;          // how long before each agenda time recording starts
    public List<RecorderTarget> Targets { get; set; } = new();
    public List<RecorderStart> Starts { get; set; } = new();

    public static string FilePath => Path.Combine(Suite.DataDir, "recorder.json");
    public static RecorderConfig Load() { try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<RecorderConfig>(File.ReadAllText(FilePath), Agent.Json) ?? new(); } catch { } return new(); }
    public void Save() => File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions(Agent.Json) { WriteIndented = true }));
}

/// <summary>Reachable false: Note says why (no answer, or vMix wants a password).</summary>
public sealed record VmixRecState(bool Reachable, bool Recording, bool MultiCorder, string Note);
public sealed record RecorderTargetState(string Name, string Host, bool Record, bool MultiCorder, bool Reachable, bool Recording, bool MultiCording, bool Missing, string Note);
/// <summary>Active: a start time in the last 15 minutes, when recording is being made sure of.</summary>
public sealed record RecorderState(bool Armed, string Machine, List<RecorderTargetState> Targets, RecorderStart? Next, RecorderStart? Active);

/// <summary>
/// The fallback recorder, run by the agent so it works with Sentry+ closed. At each start time, for 15 minutes, it makes sure
/// every vMix PC is recording (Record, MultiCorder or both) and presses Start if it isn't. Once it sees one recording it stands
/// down for that start time. It only ever starts: a recording stopped by hand (a break) is left stopped, and only logged. Alerts go out as agent events, so Sentry+ shows them.
/// </summary>
public sealed class Recorder : IAsyncDisposable
{
    /// <summary>The only vMix functions this ever calls. Never a Stop or a StartStop toggle (a toggle would stop a running recording).</summary>
    public static readonly string[] Allowed = { "StartRecording", "StartMultiCorder" };
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15), Grace = TimeSpan.FromSeconds(20);

    private sealed class Seen { public VmixRecState? Last; public DateTime OffSince, LastPress; public readonly HashSet<string> Told = new(); }

    private readonly Action<string, string> _event;     // (kind, text): "alert" or "info"
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, Seen> _seen = new();
    private readonly Func<DateTime> _now;
    private readonly string _path;
    private RecorderConfig _cfg = new();
    private DateTime _cfgTime;
    public volatile RecorderState State = new(false, Environment.MachineName, new(), null, null);

    /// <summary>run false (tests): nothing runs by itself, call Check.</summary>
    public Recorder(Action<string, string> evt, string? path = null, Func<DateTime>? now = null, bool run = true)
    {
        _event = evt; _path = path ?? RecorderConfig.FilePath; _now = now ?? (() => DateTime.Now);
        if (run) _ = Task.Run(Loop);
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await Check(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            try { await Task.Delay(3000, _cts.Token); } catch { return; }
        }
    }

    private void Reload()
    {
        try
        {
            var t = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : default;
            if (t == _cfgTime) return;
            _cfg = t == default ? new() : JsonSerializer.Deserialize<RecorderConfig>(File.ReadAllText(_path), Agent.Json) ?? new();
            _cfgTime = t;
        }
        catch (IOException) { }                     // Sentry+ is writing it: next round
        catch (JsonException) { }
    }

    public async Task Check()
    {
        Reload();
        var c = _cfg; var now = _now();
        // reported as record times, so Sentry+ and Companion show when recording starts
        var times = c.Starts.Select(s => new RecorderStart { At = s.RecordAt(c.LeadMinutes), Label = s.Label, Exact = true }).OrderBy(s => s.At).ToList();
        var active = c.Armed ? times.LastOrDefault(s => s.At <= now && now < s.At + Window) : null;
        var next = times.FirstOrDefault(s => s.At > now);
        var states = await Task.WhenAll(c.Targets.Select(t => Look(t, active, now)));
        State = new RecorderState(c.Armed, Environment.MachineName, states.ToList(), next, active);
    }

    private async Task<RecorderTargetState> Look(RecorderTarget t, RecorderStart? active, DateTime now)
    {
        string name = t.Name.Length > 0 ? t.Name : t.Host;
        if (!_seen.TryGetValue(t.Host, out var seen)) _seen[t.Host] = seen = new();
        var v = await Status(t.Host);
        var was = seen.Last; seen.Last = v;
        string key = active == null ? "" : active.At.ToString("O");

        // stops are logged, never undone: a break, or the operator splitting the file
        if (was is { Reachable: true } && v.Reachable)
        {
            if (was.Recording && !v.Recording && t.Record) _event("info", $"{name}: vMix recording stopped");
            if (was.MultiCorder && !v.MultiCorder && t.MultiCorder) _event("info", $"{name}: vMix MultiCorder stopped");
        }

        bool wantRec = t.Record && !v.Recording, wantMc = t.MultiCorder && !v.MultiCorder;
        // once it has been seen recording for this start time, it stands down: a stop after that is the operator's (a break, a new file)
        if (active != null && v.Reachable && !wantRec && !wantMc) seen.Told.Add(key + "|ok");
        bool missing = active != null && v.Reachable && (wantRec || wantMc) && !seen.Told.Contains(key + "|ok");
        if (!missing) seen.OffSince = default;
        string note = v.Note;
        if (active != null)
        {
            if (!v.Reachable)
            {
                if (seen.Told.Add(key + "|unreachable")) _event("alert", $"{name}: can't check recording for “{active.Label}”, {v.Note}");
            }
            else if (missing)
            {
                if (seen.OffSince == default) seen.OffSince = now;
                // a moment's grace, so a Start the operator is pressing right now isn't doubled
                if (now - seen.OffSince >= Grace && now - seen.LastPress >= Grace)
                {
                    seen.LastPress = now;
                    var sent = new List<string>();
                    if (wantRec && await Press(t.Host, "StartRecording")) sent.Add("Record");
                    if (wantMc && await Press(t.Host, "StartMultiCorder")) sent.Add("MultiCorder");
                    if (sent.Count > 0 && seen.Told.Add(key + "|pressed")) _event("alert", $"{name} wasn't recording for “{active.Label}”: the recorder pressed Start ({string.Join(" and ", sent)})");
                }
                if (now - active.At > Window - TimeSpan.FromSeconds(10) && seen.Told.Add(key + "|failed")) _event("alert", $"{name} still isn't recording, 15 minutes after “{active.Label}”");
                note = "should be recording";
            }
        }
        return new RecorderTargetState(name, t.Host, t.Record, t.MultiCorder, v.Reachable, v.Recording, v.MultiCorder, missing, note);
    }

    private static string Url(string host)
    {
        host = host.Trim();
        if (!host.Contains("://")) host = "http://" + host;
        var u = new UriBuilder(host);
        if (u.Port is 80 or -1 && !host.Contains(":" + u.Port)) u.Port = 8088;
        u.Path = "/api/";
        return u.Uri.ToString();
    }

    public async Task<VmixRecState> Status(string host)
    {
        try
        {
            using var r = await _http.GetAsync(Url(host), _cts.Token);
            if (r.StatusCode == HttpStatusCode.Unauthorized) return new(false, false, false, "vMix's Web Controller wants a password (turn it off, or allow this PC)");
            r.EnsureSuccessStatusCode();
            var x = XDocument.Parse(await r.Content.ReadAsStringAsync());
            bool On(string n) => string.Equals(x.Root?.Element(n)?.Value.Trim(), "True", StringComparison.OrdinalIgnoreCase);
            return new(true, On("recording"), On("multiCorder"), "");
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { return new(false, false, false, "vMix doesn't answer at " + host); }
        catch (Exception ex) when (ex is HttpRequestException or System.Xml.XmlException or UriFormatException) { return new(false, false, false, "vMix doesn't answer at " + host); }
    }

    private async Task<bool> Press(string host, string function)
    {
        if (!Allowed.Contains(function)) throw new InvalidOperationException(function + " is not a start command");
        try { using var r = await _http.GetAsync(Url(host) + "?Function=" + function, _cts.Token); return r.IsSuccessStatusCode; }
        catch { return false; }
    }

    public ValueTask DisposeAsync() { _cts.Cancel(); _http.Dispose(); return ValueTask.CompletedTask; }
}

/// <summary>Finds record start times in a client's agenda or run of show: the first item of each day and the first after each break.</summary>
public static class Agenda
{
    public sealed record Line(DateTime At, string Label, string Kind, bool Pick);      // Kind: show, break, crew

    private static readonly Regex Time = new(@"(?<![\d:])(\d{1,2})(?:[:.h](\d{2}))?\s*([ap])\.?\s?m\.?(?![a-z])|(?<![\d:])(\d{1,2})[:.h](\d{2})(?!\d)", RegexOptions.IgnoreCase);
    private static readonly Regex Date = new(@"\b(?:(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.?\s+(\d{1,2})(?!\d)|(\d{4})-(\d{2})-(\d{2}))", RegexOptions.IgnoreCase);
    private static readonly Regex Break = new(@"\b(break|lunch|coffee|recess|intermission|networking|reception|dinner|breakfast|nutrition|adjourn|conclude|end of day|day ends?)\b", RegexOptions.IgnoreCase);
    private static readonly Regex Crew = new(@"\b(load[- ]?in|load[- ]?out|crew|set[- ]?up|rehearsal|sound ?check|tech check|checks?|strike|wrap|call time|doors)\b", RegexOptions.IgnoreCase);

    public static List<Line> Parse(string text, DateTime firstDay)
    {
        var lines = new List<Line>();
        var day = firstDay.Date;
        foreach (var raw in text.Split('\n'))
        {
            var s = raw.Replace('\t', ' ').Replace('–', '-').Replace('—', '-').Trim();
            if (s.Length == 0) continue;
            if (Date.Match(s) is { Success: true } dm && ToDate(dm, firstDay) is { } d) day = d;
            var times = Time.Matches(s);
            if (times.Count == 0) continue;
            var (h, m, ap) = Parts(times[0]);
            // "12:50-1:05 PM": the first time borrows the second's am/pm, unless that puts it after the second
            if (ap == null && times.Count > 1 && Parts(times[1]) is (var h2, _, { } ap2))
            {
                int a = To24(h, ap2), b = To24(h2, ap2);
                ap = a <= b ? ap2 : ap2 == 'p' ? 'a' : 'p';
            }
            int hour = ap != null ? To24(h, ap.Value) : h is >= 1 and <= 6 ? h + 12 : h;     // no am/pm: 1–6 is afternoon on a show day
            if (hour > 23 || m > 59) continue;
            var label = Regex.Replace(Date.Replace(Time.Replace(s, ""), ""), @"^[\s\-–,|:]+|[\s\-–,|:]+$", "");
            label = Regex.Replace(label, @"\s{2,}", " ");
            if (label.Length > 80) label = label[..80] + "…";
            if (label.Length == 0) label = "(no description)";
            string kind = Break.IsMatch(label) ? "break" : Crew.IsMatch(label) ? "crew" : "show";
            lines.Add(new Line(day.AddHours(hour).AddMinutes(m), label, kind, false));
        }
        // pick the first show item of each day and the first after a break; crew items don't count either way
        var picked = new List<Line>();
        Line? prev = null;
        foreach (var l in lines)
        {
            bool pick = l.Kind == "show" && (prev == null || prev.At.Date != l.At.Date || prev.Kind == "break");
            picked.Add(l with { Pick = pick });
            if (l.Kind != "crew") prev = l;
        }
        return picked;
    }

    private static (int h, int m, char? ap) Parts(Match t) => t.Groups[1].Success
        ? (int.Parse(t.Groups[1].Value), t.Groups[2].Success ? int.Parse(t.Groups[2].Value) : 0, char.ToLowerInvariant(t.Groups[3].Value[0]))
        : (int.Parse(t.Groups[4].Value), int.Parse(t.Groups[5].Value), null);

    private static int To24(int h, char ap) => ap == 'p' ? (h % 12) + 12 : h % 12;

    private static DateTime? ToDate(Match m, DateTime firstDay)
    {
        try
        {
            if (m.Groups[3].Success) return new DateTime(int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value));
            int mon = Array.IndexOf(new[] { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" }, m.Groups[1].Value[..3].ToLowerInvariant()) + 1;
            var d = new DateTime(firstDay.Year, mon, int.Parse(m.Groups[2].Value));
            return d < firstDay.Date.AddMonths(-6) ? d.AddYears(1) : d;        // a show across New Year
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>The text of a .docx, .xlsx, .csv or .txt, one line per paragraph or row. PDFs: copy the text and paste it.</summary>
    public static string ReadText(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".txt" or ".csv" or ".tsv") return File.ReadAllText(path).Replace(',', '\t');
        using var z = ZipFile.OpenRead(path);
        string Part(string n) { using var r = new StreamReader(z.GetEntry(n)!.Open()); return r.ReadToEnd(); }
        if (ext == ".docx")
        {
            var x = Part("word/document.xml");
            // a table row is one line (its cells' paragraphs joined), so a time and its description stay together
            x = Regex.Replace(x, "<w:tr[ >].*?</w:tr>", m => Regex.Replace(m.Value, "</w:p>", " ") + "\n", RegexOptions.Singleline);
            x = Regex.Replace(x, "</w:p>", "\n"); x = Regex.Replace(x, "<w:tab/>|</w:tc>|<w:br/>", "\t");
            return WebUtility.HtmlDecode(Regex.Replace(x, "<[^>]+>", ""));
        }
        if (ext != ".xlsx") throw new NotSupportedException("Open a .docx, .xlsx, .csv or .txt file. For a PDF, copy its text and paste it in.");
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var shared = z.GetEntry("xl/sharedStrings.xml") == null ? new List<string>()
            : XDocument.Parse(Part("xl/sharedStrings.xml")).Root!.Elements(ns + "si").Select(si => string.Concat(si.Descendants(ns + "t").Select(t => t.Value))).ToList();
        var sb = new StringBuilder();
        foreach (var e in z.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet") && e.FullName.EndsWith(".xml")).OrderBy(e => e.FullName))
        {
            using var r = new StreamReader(e.Open());
            foreach (var row in XDocument.Parse(r.ReadToEnd()).Descendants(ns + "row"))
            {
                var cells = row.Elements(ns + "c").Select(c =>
                {
                    string t = (string?)c.Attribute("t") ?? "", v = c.Element(ns + "v")?.Value ?? "";
                    if (t == "s" && int.TryParse(v, out int i) && i < shared.Count) return shared[i];
                    if (t == "inlineStr") return string.Concat(c.Descendants(ns + "t").Select(x => x.Value));
                    if (t == "" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                    {
                        // Excel keeps times as a fraction of a day and dates as days since 1900
                        if (n is > 0 and < 1) return DateTime.MinValue.AddMinutes(Math.Round(n * 1440)).ToString("HH:mm");
                        if (n is > 40000 and < 60000) return DateTime.FromOADate(n).ToString(n % 1 == 0 ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm");
                        return Math.Round(n, 4).ToString(CultureInfo.InvariantCulture);
                    }
                    return v;
                });
                sb.AppendLine(string.Join("\t", cells));
            }
        }
        return sb.ToString();
    }
}

/// <summary>Finds vMix on the network: asks ports 8088 and 8089 (vMix's Web Controller, read-only /api) on this PC, on every address in this PC's
/// own /24 networks, and on the PCs Sentry+ knows. Names come from the network (DNS / NetBIOS), else the IP.</summary>
public static class VmixFinder
{
    public sealed record Found(string Name, string Host, string Version)
    {
        public string Display => $"{Name}   {Host}   " + (Version.Length > 0 ? "vMix " + Version : "vMix (asks for a password)");
    }

    public static async Task<List<Found>> Find(IEnumerable<string> alsoTry, CancellationToken ct = default)
    {
        var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(u => u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254."))
            .Select(u => u.Address.GetAddressBytes()).ToList();
        var ips = new HashSet<string> { "127.0.0.1" };
        // shortcut: only the /24 around each of this PC's addresses (254 hosts each), plus the PCs Sentry+ knows; a bigger network needs the IP typed
        foreach (var b in own) for (int i = 1; i < 255; i++) if (i != b[3]) ips.Add($"{b[0]}.{b[1]}.{b[2]}.{i}");
        foreach (var ip in alsoTry) if (IPAddress.TryParse(ip, out var a) && !own.Any(o => o.SequenceEqual(a.GetAddressBytes()))) ips.Add(ip);

        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(700) };
        using var gate = new SemaphoreSlim(64);
        // shortcut: only vMix's default 8088 and 8089 (a common move off 8088); any other port needs the address typed with :port
        var found = await Task.WhenAll(ips.SelectMany(ip => new[] { 8088, 8089 }, (ip, port) => (ip, port)).Select(async a =>
        {
            var (ip, port) = a;
            string host = port == 8088 ? ip : $"{ip}:{port}";
            await gate.WaitAsync(ct);
            try
            {
                using var r = await http.GetAsync($"http://{ip}:{port}/api/", ct);
                if (r.StatusCode == HttpStatusCode.Unauthorized) return new Found(await NameOf(ip), host, "");
                if (!r.IsSuccessStatusCode) return null;
                var x = XDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                return x.Root?.Name.LocalName == "vmix" ? new Found(await NameOf(ip), host, x.Root.Element("version")?.Value ?? "?") : null;
            }
            catch { return null; }
            finally { gate.Release(); }
        }));
        return found.OfType<Found>().OrderBy(f => !f.Host.StartsWith("127.0.0.1")).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<string> NameOf(string ip)
    {
        if (ip == "127.0.0.1") return Environment.MachineName + " (this PC)";
        try
        {
            using var t = new CancellationTokenSource(1500);
            var e = await Dns.GetHostEntryAsync(ip, t.Token);
            var n = e.HostName.Split('.')[0];
            return n.Length > 0 && !IPAddress.TryParse(e.HostName, out _) ? n.ToUpperInvariant() : ip;
        }
        catch { return ip; }
    }
}
