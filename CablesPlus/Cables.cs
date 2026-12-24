using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace CablesPlus;

/// <summary>One side of a cable (Input = apps play into it, Output = apps record from it), or a stray endpoint wearing a cable's name.</summary>
public sealed record Endpoint(string Id, string Letter, bool IsInput, string Name, string Adapter, string Icon, int Rate, int Bits, int Channels, DeviceState State, string ParentInstance)
{
    public bool IsCable => Letter != "";
    public string WantName => Cables.StandardName(Letter, IsInput);
    public bool NameOk => Cables.NameFits(Letter, IsInput, Name);
    /// <summary>Still pointing at an icon an older Cables+ set; restarting the cable's driver puts VB-Audio's own back.</summary>
    public bool OldPin => Icon.StartsWith(Cables.PinDir, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// VB-Audio cables, found by their driver's hardware ID (the names are the thing that breaks).
/// Formats go through IPolicyConfig, the same call as the Sound control panel; names through the endpoint's property store.
/// Icons are left to VB-Audio: its own checker (and Voicemeeter's warning) counts any other icon as a broken install.
/// </summary>
public static class Cables
{
    /// <summary>VB-Audio hardware IDs → our letters. "M" is only the internal key for the plain cable; it is shown and named just "CABLE".</summary>
    public static readonly Dictionary<string, string> Letters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VBAudioVACWDM"] = "M", ["VBAudioVACAWDM"] = "A", ["VBAudioVACBWDM"] = "B", ["VBAudio101WDMCableC"] = "C", ["VBAudio102WDMCableD"] = "D",
    };
    public static readonly string[] Order = { "M", "A", "B", "C", "D" };
    public static readonly int[] Rates = { 44100, 48000, 96000 };
    /// <summary>Where older Cables+ pointed the endpoints' icons; only read now, to spot cables that still use them.</summary>
    public static string PinDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Showstream", "Cables+", "Pins");

    /// <summary>VB-Audio's own name for a cable side: "CABLE Input", "CABLE-A Output"…</summary>
    public static string StandardName(string letter, bool input) => $"{(letter == "M" ? "CABLE" : "CABLE-" + letter)} {(input ? "Input" : "Output")}";

    /// <summary>A name is fine if it's this cable's (starts "CABLE-A ") and isn't the other side's. Newer VB drivers give a cable a second
    /// playback side with its own name, and nothing tells the two sides apart once renamed, so any name of this cable is left alone.</summary>
    public static bool NameFits(string letter, bool input, string name) =>
        name.StartsWith(letter == "M" ? "CABLE " : $"CABLE-{letter} ", StringComparison.Ordinal) && name != StandardName(letter, !input);

    static readonly PropertyKey DeviceDesc = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
    static readonly PropertyKey AdapterName = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 6);
    static readonly PropertyKey AdapterInstance = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2);
    static readonly PropertyKey IconPath = new(new Guid("259abffc-50a7-47ce-af08-68c9a7d73366"), 12);
    static readonly PropertyKey DeviceFormat = new(new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), 0);
    static readonly PropertyKey FormFactor = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    /// <summary>Every cable endpoint, plus any other endpoint whose name starts with "CABLE" (a name that moved onto other hardware).</summary>
    public static List<Endpoint> Scan()
    {
        var list = new List<Endpoint>();
        using var en = new MMDeviceEnumerator();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.All, DeviceState.All))
            using (d)
            {
                PropertyStore p;
                try { p = d.Properties; } catch { continue; }
                string name = Str(p, DeviceDesc), parent = Str(p, AdapterInstance);
                int dot = parent.IndexOf('}');                       // "{1}.ROOT\MEDIA\0002"
                if (dot >= 0 && dot + 2 <= parent.Length) parent = parent[(dot + 2)..];
                string letter = parent.Length > 0 && LetterOf(parent) is string l ? l : "";
                if (letter == "" && !name.StartsWith("CABLE", StringComparison.OrdinalIgnoreCase)) continue;
                var (rate, bits, ch) = Format(p.Contains(DeviceFormat) ? p[DeviceFormat].Value as byte[] : null);
                list.Add(new Endpoint(d.ID, letter, d.DataFlow == DataFlow.Render, name, Str(p, AdapterName), Str(p, IconPath), rate, bits, ch, d.State, parent));
            }
        return list.OrderBy(e => e.IsCable ? 0 : 1).ThenBy(e => Array.IndexOf(Order, e.Letter)).ThenBy(e => e.IsInput ? 0 : 1).ThenBy(e => e.Name).ToList();
    }

    static string Str(PropertyStore p, PropertyKey k) { try { return p.Contains(k) ? p[k].Value as string ?? "" : ""; } catch { return ""; } }

    /// <summary>ROOT\MEDIA\0002 → its hardware ID → our letter; null when it isn't a VB-Audio cable.</summary>
    public static string? LetterOf(string instance)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instance);
        return k?.GetValue("HardwareID") is string[] ids ? ids.Select(i => Letters.GetValueOrDefault(i)).FirstOrDefault(l => l != null) : null;
    }

    /// <summary>WAVEFORMATEX: channels at 2, sample rate at 4, bits at 14.</summary>
    public static (int Rate, int Bits, int Channels) Format(byte[]? wfx) =>
        wfx is { Length: >= 16 } ? (BitConverter.ToInt32(wfx, 4), BitConverter.ToUInt16(wfx, 14), BitConverter.ToUInt16(wfx, 2)) : (0, 0, 0);

    /// <summary>A copy of a WAVEFORMATEX(TENSIBLE) at a new sample rate; bits and channels stay.</summary>
    public static byte[] WithRate(byte[] wfx, int rate)
    {
        var b = (byte[])wfx.Clone();
        int block = BitConverter.ToUInt16(b, 12);
        BitConverter.GetBytes(rate).CopyTo(b, 4);
        BitConverter.GetBytes(rate * block).CopyTo(b, 8);   // average bytes per second
        return b;
    }

    // ---- writes (the app runs as admin: the property store and pnputil need it)

    public static void SetRate(Endpoint e, int rate)
    {
        var pc = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            byte[] dev = Read(pc.GetDeviceFormat(e.Id, false, out var pd), pd), mix = Read(pc.GetMixFormat(e.Id, out var pm), pm);
            IntPtr a = Marshal.AllocCoTaskMem(dev.Length), b = Marshal.AllocCoTaskMem(mix.Length);
            try
            {
                Marshal.Copy(WithRate(dev, rate), 0, a, dev.Length); Marshal.Copy(WithRate(mix, rate), 0, b, mix.Length);
                Marshal.ThrowExceptionForHR(pc.SetDeviceFormat(e.Id, a, b));
            }
            finally { Marshal.FreeCoTaskMem(a); Marshal.FreeCoTaskMem(b); }
        }
        finally { Marshal.ReleaseComObject(pc); }
    }

    static byte[] Read(int hr, IntPtr p)
    {
        Marshal.ThrowExceptionForHR(hr);
        try { int size = 18 + Marshal.ReadInt16(p, 16); var b = new byte[size]; Marshal.Copy(p, b, 0, size); return b; }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    /// <summary>Puts the cable's standard name back.</summary>
    public static void FixName(Endpoint e) => Rename(e, e.WantName);

    /// <summary>The kind of name Windows gives this kind of connection. Windows keeps no copy of a renamed endpoint's old name.</summary>
    public static string PlainName(Endpoint e)
    {
        using var en = new MMDeviceEnumerator();
        using var d = en.GetDevice(e.Id);
        var p = d.Properties;
        int f = p.Contains(FormFactor) ? Convert.ToInt32(p[FormFactor].Value) : -1;   // EndpointFormFactor
        return f switch
        {
            1 => "Speakers", 2 => e.IsInput ? "Line Out" : "Line In", 3 => "Headphones", 4 => "Microphone", 5 => "Headset",
            8 => "Digital Audio (S/PDIF)", 9 => "Display Audio", _ => e.IsInput ? "Output" : "Input",
        };
    }

    public static void Rename(Endpoint e, string name)
    {
        using var en = new MMDeviceEnumerator();
        using var d = en.GetDevice(e.Id);
        d.GetPropertyInformation(NAudio.CoreAudioApi.Interfaces.StorageAccessMode.ReadWrite);
        var p = d.Properties;
        SetString(p, DeviceDesc, name);
        p.Commit();
    }

    static void SetString(PropertyStore p, PropertyKey k, string value)
    {
        var v = new NAudio.CoreAudioApi.Interfaces.PropVariant { vt = (short)VarEnum.VT_LPWSTR, pointerValue = Marshal.StringToCoTaskMemUni(value) };
        try { p.SetValue(k, v); } finally { Marshal.FreeCoTaskMem(v.pointerValue); }
    }

    /// <summary>pnputil /restart-device for a cable's driver.</summary>
    public static string PnpUtil(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("pnputil.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(30_000);
        if (p.ExitCode is not (0 or 3010)) throw new InvalidOperationException(o.Trim().Split('\n').LastOrDefault()?.Trim() ?? "pnputil failed");   // 3010: done, restart suggested
        return o;
    }

    /// <summary>The cable drivers (ROOT\MEDIA\000n), one per letter.</summary>
    public static Dictionary<string, string> Drivers(IEnumerable<Endpoint> eps) =>
        eps.Where(e => e.IsCable).GroupBy(e => e.Letter).ToDictionary(g => g.Key, g => g.First().ParentInstance);

    /// <summary>VB-Audio's own control panel for a cable (its internal sample rate and latency live there).</summary>
    public static string? VbPanel(string letter)
    {
        string dir = letter == "M" ? "CABLE" : "CABLE-" + letter;
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            var f = Path.Combine(root, "VB", dir, "VBCABLE_ControlPanel.exe");
            if (File.Exists(f)) return f;
        }
        return null;
    }

    // IPolicyConfig: undocumented, what the Sound control panel uses to set an endpoint's format. Unchanged since Windows 7.
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] class PolicyConfigClient { }
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.Bool)] bool getDefault, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
    }
}
