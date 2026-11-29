namespace PptNdi;

/// <summary>Throttled error log at %APPDATA%\PptNdi\log.txt (same message logged at most every 10 s).</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTime> Last = new();
    public static string FilePath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PromptPlus", "log.txt");

    public static void Write(string area, Exception ex) => Write(area, ex.ToString());

    public static void Write(string area, string msg)
    {
        lock (Gate)
        {
            var key = area + msg;
            if (Last.TryGetValue(key, out var t) && (DateTime.UtcNow - t).TotalSeconds < 10) return;
            Last[key] = DateTime.UtcNow;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss.fff} [{area}] {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
