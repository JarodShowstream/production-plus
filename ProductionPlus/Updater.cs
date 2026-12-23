using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace ProductionPlus;

/// <summary>
/// Checks GitHub for a newer Production+ release and installs it: downloads the release installer,
/// checks its SHA-256 against the digest GitHub publishes for the asset, then runs it.
/// </summary>
public static class Updater
{
    public const string Repo = "JarodShowstream/production-plus";
    public const string AssetName = "Production-Plus-Setup.exe";

    public sealed record Release(Version Version, string Tag, string Url, long Size, string? Sha256, string Page);

    public static Version Current
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var v = (info ?? "").Split('+')[0];
            return Version.TryParse(v, out var parsed) ? parsed : Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        }
    }

    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("ProductionPlus-Updater");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    /// <summary>The latest published release, or null if GitHub can't be reached or has no installer.</summary>
    public static Task<Release?> Latest() => Find("latest", AssetName);

    /// <summary>A file of the release that matches this version (e.g. an optional app's zip), or null if that release doesn't have it.</summary>
    public static Task<Release?> ThisVersion(string asset) => Find("tags/v" + Current.ToString(3), asset);

    static async Task<Release?> Find(string which, string asset)
    {
        using var http = Http();
        using var resp = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/{which}");
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var r = doc.RootElement;
        string tag = r.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var ver)) return null;
        foreach (var a in r.GetProperty("assets").EnumerateArray())
        {
            if (!string.Equals(a.GetProperty("name").GetString(), asset, StringComparison.OrdinalIgnoreCase)) continue;
            string? sha = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String && d.GetString()!.StartsWith("sha256:")
                ? d.GetString()!["sha256:".Length..] : null;
            return new Release(ver, tag, a.GetProperty("browser_download_url").GetString()!, a.GetProperty("size").GetInt64(), sha, r.GetProperty("html_url").GetString() ?? "");
        }
        return null;
    }

    /// <summary>What's new: the release commit's message (its bullet list), without the attribution line. "" if GitHub can't say.</summary>
    public static async Task<string> Notes(Release r)
    {
        try
        {
            using var http = Http();
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/commits/{Uri.EscapeDataString(r.Tag)}"));
            var msg = doc.RootElement.GetProperty("commit").GetProperty("message").GetString() ?? "";
            var lines = msg.Replace("\r", "").Split('\n').Skip(1).Where(l => !l.StartsWith("Co-Authored-By", StringComparison.OrdinalIgnoreCase));
            return string.Join("\n", lines).Trim();
        }
        catch { return ""; }
    }

    public static bool IsNewer(Release r) => Normal(r.Version) > Normal(Current);
    static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Download the installer to a temp folder and verify it. Returns the file path.</summary>
    public static async Task<string> Download(Release r, IProgress<double> progress, CancellationToken ct = default, string? name = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ProductionPlusUpdate");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, name ?? $"Production-Plus-Setup-{r.Tag}.exe");
        using var http = Http();
        using (var resp = await http.GetAsync(r.Url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? r.Size;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(file);
            var buf = new byte[1 << 16]; long got = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                got += n; if (total > 0) progress.Report(got / (double)total);
            }
        }
        if (new FileInfo(file).Length != r.Size) { File.Delete(file); throw new InvalidDataException("The download was incomplete. Try again."); }
        if (r.Sha256 != null)
        {
            await using var fs = File.OpenRead(file);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (!hash.Equals(r.Sha256, StringComparison.OrdinalIgnoreCase)) { fs.Close(); File.Delete(file); throw new InvalidDataException("The download didn't match GitHub's checksum, so it wasn't run."); }
        }
        return file;
    }

    /// <summary>Start the installer (it updates the existing install in place and closes the running apps itself).</summary>
    public static void RunInstaller(string file)
    {
        string dir = AppContext.BaseDirectory.TrimEnd('\\');
        Process.Start(new ProcessStartInfo(file, $"\"/dir={dir}\"") { UseShellExecute = true });
    }
}
