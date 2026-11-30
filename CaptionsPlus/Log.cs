namespace CaptionsPlus;

public static class Log
{
    static readonly object Gate = new();
    public static string Path { get; } = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CaptionsPlus", "log.txt");
    public static void Write(string where, object what)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                if (File.Exists(Path) && new FileInfo(Path).Length > 2_000_000) File.Delete(Path);
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{where}] {what}{Environment.NewLine}");
            }
        }
        catch { }
    }
}

/// <summary>
/// A windowed app has no stdout/stderr; whisper.cpp printing to them makes the C runtime kill the process
/// (0xC0000409). Point both at NUL once. (Same fix as Prompt+.)
/// </summary>
internal static class CrtStdio
{
    [System.Runtime.InteropServices.DllImport("ucrtbase.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    static extern IntPtr __acrt_iob_func(uint index);
    [System.Runtime.InteropServices.DllImport("ucrtbase.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl, CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    static extern IntPtr freopen(string path, string mode, IntPtr stream);
    static bool _done;
    public static void EnsureValid()
    {
        if (_done) return;
        _done = true;
        try { freopen("NUL", "w", __acrt_iob_func(1)); freopen("NUL", "w", __acrt_iob_func(2)); }
        catch (Exception ex) { Log.Write("CrtStdio", ex); }
    }
}
