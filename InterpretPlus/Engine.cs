using System.Diagnostics;
using System.Text.Json;

namespace InterpretPlus;

public sealed record SegmentResult(int Id, string Lang, string Text, string Translation, short[] Tts, int TtsRate, string Timing);

/// <summary>A speech engine: language probe on the start of a segment, then recognise + translate + speak the whole segment.</summary>
public interface IEngine : IDisposable
{
    string Name { get; }
    Task Start();
    void Probe(int id, short[] pcm16k);
    void Segment(int id, short[] pcm16k, Dictionary<string, string> glossary);
    event Action<int, string, double>? ProbeResult;
    event Action<SegmentResult>? SegmentDone;
    event Action<string>? Status;
}

/// <summary>Local engine: the worker.py process from the local translation pack (faster-whisper, Marian, Piper).</summary>
public sealed class LocalEngine : IEngine
{
    public string Name => "Local";
    public event Action<int, string, double>? ProbeResult;
    public event Action<SegmentResult>? SegmentDone;
    public event Action<string>? Status;
    readonly string _pack;
    Process? _p;
    readonly object _write = new();

    public LocalEngine(string packDir) { _pack = packDir; }

    public static string DefaultPack()
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InterpretPlus", "pack");
        if (File.Exists(Path.Combine(installed, "py", "Scripts", "python.exe"))) return installed;
        // development: the pack built next to the sources
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var dev = Path.Combine(d.FullName, "pack-build");
            if (File.Exists(Path.Combine(dev, "py", "Scripts", "python.exe"))) return dev;
            dev = Path.Combine(d.FullName, "InterpretPlus", "pack-build");
            if (File.Exists(Path.Combine(dev, "py", "Scripts", "python.exe"))) return dev;
        }
        return installed;
    }

    public Task Start()
    {
        var py = Path.Combine(_pack, "py", "Scripts", "python.exe");
        var worker = Path.Combine(AppContext.BaseDirectory, "engine", "worker.py");
        if (!File.Exists(py)) throw new FileNotFoundException("The local translation pack isn't installed. Download it from Settings, or use Cloud.");
        var psi = new ProcessStartInfo(py, $"-u \"{worker}\"")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        psi.Environment["INTERPRET_PACK"] = _pack;
        // CUDA libraries that came with the pack (nvidia-cublas / cudnn wheels)
        var site = Path.Combine(_pack, "py", "Lib", "site-packages", "nvidia");
        if (Directory.Exists(site))
            psi.Environment["PATH"] = string.Join(";", Directory.GetDirectories(site).Select(d => Path.Combine(d, "bin")).Where(Directory.Exists)) + ";" + Environment.GetEnvironmentVariable("PATH");
        _p = Process.Start(psi)!;
        var ready = new TaskCompletionSource();
        Status?.Invoke("Loading the local models…");
        _p.ErrorDataReceived += (_, e) => { if (e.Data != null) Debug.WriteLine("[worker] " + e.Data); };
        _p.BeginErrorReadLine();
        new Thread(() =>
        {
            string? line;
            while ((line = _p.StandardOutput.ReadLine()) != null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    switch (r.GetProperty("op").GetString())
                    {
                        case "ready": Status?.Invoke($"Local engine ready ({r.GetProperty("device").GetString()?.ToUpperInvariant()})"); ready.TrySetResult(); break;
                        case "probe": ProbeResult?.Invoke(r.GetProperty("id").GetInt32(), r.GetProperty("lang").GetString()!, r.GetProperty("p").GetDouble()); break;
                        case "segment":
                        {
                            var tts = r.GetProperty("tts").GetString() ?? "";
                            var bytes = tts.Length > 0 ? Convert.FromBase64String(tts) : Array.Empty<byte>();
                            var pcm = new short[bytes.Length / 2]; Buffer.BlockCopy(bytes, 0, pcm, 0, pcm.Length * 2);
                            string timing = r.TryGetProperty("ms", out var ms) ? string.Join(" ", ms.EnumerateObject().Select(p => $"{p.Name} {p.Value}")) : "";
                            SegmentDone?.Invoke(new SegmentResult(r.GetProperty("id").GetInt32(), r.GetProperty("lang").GetString()!, r.GetProperty("text").GetString() ?? "",
                                r.GetProperty("translation").GetString() ?? "", pcm, r.GetProperty("tts_rate").GetInt32(), timing));
                            break;
                        }
                        case "error": Status?.Invoke("Engine error: " + r.GetProperty("error").GetString()); break;
                    }
                }
                catch (Exception ex) { Status?.Invoke("Engine message failed: " + ex.GetType().Name + " " + ex.Message); }
            }
            Status?.Invoke("Local engine stopped");
            ready.TrySetException(new InvalidOperationException("The local engine stopped while loading."));
        }) { IsBackground = true, Name = "Interpret+ worker reader" }.Start();
        return ready.Task;
    }

    void Send(object o)
    {
        var p = _p; if (p == null || p.HasExited) return;
        var json = JsonSerializer.Serialize(o);
        lock (_write) { p.StandardInput.WriteLine(json); p.StandardInput.Flush(); }
    }

    static string B64(short[] pcm) { var b = new byte[pcm.Length * 2]; Buffer.BlockCopy(pcm, 0, b, 0, b.Length); return Convert.ToBase64String(b); }
    public void Probe(int id, short[] pcm16k) => Send(new { op = "probe", id, pcm = B64(pcm16k) });
    public void Segment(int id, short[] pcm16k, Dictionary<string, string> glossary) => Send(new { op = "segment", id, pcm = B64(pcm16k), glossary });

    public void Dispose()
    {
        try { _p?.StandardInput.Close(); if (_p != null && !_p.WaitForExit(1500)) _p.Kill(); } catch { }
    }
}
