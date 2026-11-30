using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InterpretPlus;

/// <summary>
/// Talks to the Interpret+ sign-in helper (WordPress plugin or AWS Lambda), which holds the Zoom secret and Azure key.
/// Sign-in: the browser opens the helper's /zoom/login, Zoom sends the browser back to localhost:9094 with a code,
/// the helper swaps the code for tokens. The refresh token is kept encrypted for this Windows user, so it's once per laptop.
/// </summary>
public sealed class Helper
{
    public const string DefaultUrl = "https://showstream.ca/wp-json/interpretplus/v1";
    const string Callback = "http://localhost:9094/zoom/callback";
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("InterpretPlus.signin");
    static string SavedPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "InterpretPlus", "signin.dat");

    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly SemaphoreSlim _lock = new(1, 1);
    public string BaseUrl { get; set; }
    public string? Email { get; private set; }
    string? _access, _refresh; DateTime _expires;
    public bool SignedIn => _refresh != null && Email != null;
    public event Action? Changed;

    public Helper(string baseUrl) { BaseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultUrl : baseUrl).TrimEnd('/'); }

    public sealed class HelperException(string message, int status = 0) : Exception(message) { public int Status { get; } = status; }

    // ---------- sign-in ----------

    /// <summary>Signs in again with the saved refresh token. Returns false if there is none or it no longer works.</summary>
    public async Task<bool> Restore()
    {
        try
        {
            if (!File.Exists(SavedPath)) return false;
            var saved = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(SavedPath), Entropy, DataProtectionScope.CurrentUser));
            var j = JsonNode.Parse(saved)!;
            _refresh = (string?)j["refresh_token"]; Email = (string?)j["email"];
            if (_refresh == null) return false;
            await Refresh();
            return true;
        }
        catch (HelperException ex) when (ex.Status is 400 or 401 or 403) { SignOut(); throw; }
    }

    public async Task SignIn(CancellationToken ct)
    {
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://localhost:9094/");
        try { listener.Start(); }
        catch (HttpListenerException) { throw new HelperException("Port 9094 is busy. Close the other Interpret+ window or app using it, then try again."); }
        Process.Start(new ProcessStartInfo($"{BaseUrl}/zoom/login?state={state}") { UseShellExecute = true });

        string? code = null, error = null;
        using (ct.Register(() => { try { listener.Stop(); } catch { } }))
        {
            while (code == null && error == null)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                var q = ctx.Request.QueryString;
                bool ours = ctx.Request.Url?.AbsolutePath.TrimEnd('/') == "/zoom/callback" && q["state"] == state;
                if (ours) { code = q["code"]; error = q["error"] ?? (code == null ? "Zoom didn't send a sign-in code" : null); }
                var html = ours && code != null
                    ? "<h2>Signed in to Interpret+</h2><p>You can close this tab and go back to Interpret+.</p>"
                    : "<h2>Interpret+ sign-in didn't finish</h2><p>Go back to Interpret+ and try again.</p>";
                var bytes = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Interpret+</title><body style=\"font-family:Segoe UI,sans-serif;background:#15151a;color:#eee;padding:40px\">{html}</body>");
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.OutputStream.WriteAsync(bytes, ct);
                ctx.Response.Close();
            }
        }
        if (error != null) throw new HelperException("Zoom sign-in: " + error);
        var t = await Send(HttpMethod.Post, "/zoom/token", new { code, redirect_uri = Callback }, auth: false);
        Take(t);
    }

    public void SignOut()
    {
        _access = _refresh = Email = null;
        try { File.Delete(SavedPath); } catch { }
        Changed?.Invoke();
    }

    async Task Refresh()
    {
        var t = await Send(HttpMethod.Post, "/zoom/refresh", new { refresh_token = _refresh }, auth: false);
        Take(t);
    }

    void Take(JsonNode t)
    {
        _access = (string?)t["access_token"]; _refresh = (string?)t["refresh_token"] ?? _refresh; Email = (string?)t["email"];
        _expires = DateTime.UtcNow.AddSeconds(((int?)t["expires_in"] ?? 3600) - 120);
        // Zoom hands out a new refresh token each time; keep the newest
        var json = JsonSerializer.Serialize(new { refresh_token = _refresh, email = Email });
        Directory.CreateDirectory(Path.GetDirectoryName(SavedPath)!);
        File.WriteAllBytes(SavedPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser));
        Changed?.Invoke();
    }

    async Task<string> Access()
    {
        await _lock.WaitAsync();
        try
        {
            if (_refresh == null) throw new HelperException("Sign in with Zoom first", 401);
            if (_access == null || DateTime.UtcNow >= _expires) await Refresh();
            return _access!;
        }
        finally { _lock.Release(); }
    }

    // ---------- calls ----------

    public async Task<JsonNode> Health() => await Send(HttpMethod.Get, "/health", null, auth: false);

    public Task<JsonNode> JoinPass(string meetingNumber) => Send(HttpMethod.Post, "/zoom/join", new { meeting_number = meetingNumber });
    public Task<JsonNode> AzurePass() => Send(HttpMethod.Post, "/azure/token", new { });

    public sealed record PresetInfo(string Name, DateTime Updated, string By);
    public async Task<List<PresetInfo>> Presets()
    {
        var j = await Send(HttpMethod.Get, "/presets", null);
        return (j["presets"]?.AsArray() ?? []).Select(p => new PresetInfo((string?)p!["name"] ?? "",
            DateTimeOffset.FromUnixTimeSeconds((long?)p["updated"] ?? 0).LocalDateTime, (string?)p["by"] ?? "")).ToList();
    }
    public async Task<ShowPreset> LoadPreset(string name)
    {
        var j = await Send(HttpMethod.Get, "/presets/" + Uri.EscapeDataString(name), null);
        return j["data"]?.Deserialize<ShowPreset>() ?? new ShowPreset();
    }
    public Task SavePreset(string name, ShowPreset p) => Send(HttpMethod.Post, "/presets/" + Uri.EscapeDataString(name), new { data = p });
    public Task DeletePreset(string name) => Send(HttpMethod.Delete, "/presets/" + Uri.EscapeDataString(name), null);

    async Task<JsonNode> Send(HttpMethod method, string path, object? body, bool auth = true)
    {
        using var req = new HttpRequestMessage(method, BaseUrl + path);
        if (auth)
        {
            var token = await Access();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("X-Zoom-Token", token); // some web hosts strip the Authorization header
        }
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        HttpResponseMessage res;
        try { res = await _http.SendAsync(req); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw new HelperException("Can't reach the sign-in helper: " + ex.Message); }
        var text = await res.Content.ReadAsStringAsync();
        JsonNode? j = null; try { j = JsonNode.Parse(text); } catch { }
        if (!res.IsSuccessStatusCode)
            throw new HelperException((string?)j?["error"] ?? (string?)j?["message"] ?? $"Sign-in helper error (HTTP {(int)res.StatusCode})", (int)res.StatusCode);
        return j ?? throw new HelperException("The sign-in helper sent back something unexpected. Check the helper address.");
    }
}

/// <summary>Settings shared per client through the helper.</summary>
public sealed class ShowPreset
{
    public string Glossary { get; set; } = "";
    public double LookaheadSec { get; set; } = 1.5;
    public double DuckUnderVoice { get; set; } = 0.35;
    public string MeetingNumber { get; set; } = "";
}

public sealed class RecentMeeting
{
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime Used { get; set; }
    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Fmt(Number) : $"{Name}  ·  {Fmt(Number)}";
    public static string Fmt(string n) => n.Length is 10 or 11 ? $"{n[..3]} {n[3..(n.Length - 4)]} {n[^4..]}" : n;
}
