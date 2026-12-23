using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace PptSetup
{
    /// <summary>
    /// Runtimes the suite needs that aren't part of it: the NDI Runtime (every NDI output) and the
    /// Microsoft Visual C++ 2015-2022 runtime (Whisper voice follow). Missing ones are downloaded from
    /// the vendors' official links, their code signatures checked, then installed silently in one
    /// elevated step (a single Windows admin prompt).
    /// </summary>
    static class Deps
    {
        public sealed class Dep
        {
            public string Key, Name, Url, SilentArgs, Signer;
            public Func<bool> Installed;
        }

        public static readonly Dep Ndi = new Dep
        {
            Key = "ndi", Name = "NDI Runtime",
            Url = "http://ndi.link/NDIRedistV6",                     // NDI's official runtime link for app installers
            SilentArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
            Signer = "NDI|Vizrt|NewTek",
            Installed = NdiInstalled,
        };

        public static readonly Dep Vc = new Dep
        {
            Key = "vc", Name = "Microsoft Visual C++ runtime",
            Url = "https://aka.ms/vs/17/release/vc_redist.x64.exe",  // Microsoft's permanent link to the latest x64 redist
            SilentArgs = "/install /quiet /norestart",
            Signer = "Microsoft Corporation",
            Installed = VcInstalled,
        };

        public static readonly Dep[] All = { Ndi, Vc };

        public static Dep[] Missing() => All.Where(d => !d.Installed()).ToArray();

        public static bool NdiInstalled()
        {
            foreach (var v in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5" })
            {
                var d = Environment.GetEnvironmentVariable(v, EnvironmentVariableTarget.Machine) ?? Environment.GetEnvironmentVariable(v);
                if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "Processing.NDI.Lib.x64.dll"))) return true;
            }
            return false;
        }

        /// <summary>VC++ 14.x x64, recent enough for the Whisper build we ship (14.40 = VS 2022 17.10).</summary>
        public static bool VcInstalled()
        {
            try
            {
                using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var k = hk.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64"))
                {
                    if (k == null || Convert.ToInt32(k.GetValue("Installed", 0)) != 1) return false;
                    int major = Convert.ToInt32(k.GetValue("Major", 0)), minor = Convert.ToInt32(k.GetValue("Minor", 0));
                    return major > 14 || (major == 14 && minor >= 40);
                }
            }
            catch { return false; }
        }

        /// <summary>Copies machine-wide environment changes (e.g. NDI_RUNTIME_DIR_V6) into this process, so apps launched from setup see them.</summary>
        public static void RefreshEnvironment()
        {
            foreach (var v in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5" })
            {
                var m = Environment.GetEnvironmentVariable(v, EnvironmentVariableTarget.Machine);
                if (!string.IsNullOrEmpty(m)) Environment.SetEnvironmentVariable(v, m);
            }
        }

        // ------------------------------------------------------------ download + verify (normal user)
        public static string Download(Dep d, string folder, Action<double> progress)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, d.Key + "_setup.exe");
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "Production+ Setup";
                wc.DownloadProgressChanged += (s, e) => { if (e.TotalBytesToReceive > 0) progress(e.BytesReceived / (double)e.TotalBytesToReceive); };
                var t = wc.DownloadFileTaskAsync(new Uri(d.Url), file);
                t.Wait();
            }
            if (!SignedBy(file, d.Signer)) { try { File.Delete(file); } catch { } throw new Exception(d.Name + " download isn't signed by its publisher, so it wasn't installed."); }
            return file;
        }

        /// <summary>Valid Authenticode signature (WinVerifyTrust) from the expected publisher.</summary>
        public static bool SignedBy(string file, string signerPattern)
        {
            if (!WinTrust.Verify(file)) return false;
            try
            {
                var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
                string subject = cert.GetNameInfo(X509NameType.SimpleName, false) + " " + cert.Subject;
                return signerPattern.Split('|').Any(p => subject.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            catch { return false; }
        }

        /// <summary>
        /// Runs the downloaded installers in one elevated copy of this setup (one admin prompt).
        /// Returns null when everything worked, else a message. Declining the prompt is not an error for the main install.
        /// </summary>
        public static string InstallElevated(IList<(Dep dep, string file)> items, bool firewall = false)
        {
            if (items.Count == 0 && !firewall) return null;
            var self = Process.GetCurrentProcess().MainModule.FileName;
            var args = "/deps " + string.Join(" ", items.Select(i => $"\"{i.dep.Key}={i.file}\"")) + (firewall ? " firewall=add" : "");
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(self, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
                {
                    p.WaitForExit();
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return "Administrator permission was declined. " + (items.Count > 0 ? string.Join(" and ", items.Select(i => i.dep.Name)) + " wasn't installed. " : "") +
                       (firewall ? "The firewall wasn't opened, so other PCs may not reach this one. Run setup again to allow it." : "");
            }
            string fw = firewall && !Firewall.Present() ? "The Windows firewall rules couldn't be added, so other PCs may not reach this one. " : "";
            var still = items.Where(i => !i.dep.Installed()).Select(i => i.dep.Name).ToList();
            return still.Count == 0 ? (fw.Length > 0 ? fw : null) : fw + string.Join(" and ", still) + " didn't install. You can install " + (still.Count > 1 ? "them" : "it") + " by hand: " +
                   string.Join(", ", items.Where(i => still.Contains(i.dep.Name)).Select(i => i.dep.Key == "ndi" ? "ndi.video/tools" : "aka.ms/vs/17/release/vc_redist.x64.exe"));
        }

        /// <summary>The elevated side: "Setup.exe /deps key=path …". Re-checks each signature before running it.</summary>
        public static int RunElevated(string[] args)
        {
            int failures = 0;
            foreach (var a in args.Skip(1))
            {
                int eq = a.IndexOf('=');
                if (eq <= 0) continue;
                if (a == "firewall=add" || a == "firewall=remove") { if (!Firewall.Set(a == "firewall=add")) failures++; continue; }
                var dep = All.FirstOrDefault(d => d.Key == a.Substring(0, eq));
                var file = a.Substring(eq + 1);
                if (dep == null || !File.Exists(file) || !SignedBy(file, dep.Signer)) { failures++; continue; }
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo(file, dep.SilentArgs) { UseShellExecute = false, CreateNoWindow = true }))
                    {
                        p.WaitForExit(10 * 60 * 1000);
                        if (p.ExitCode != 0 && p.ExitCode != 3010 && p.ExitCode != 1638) failures++;   // 3010 = reboot needed, 1638 = newer already there
                    }
                }
                catch { failures++; }
            }
            return failures;
        }

        /// <summary>
        /// Lets other PCs on the same network reach the agent and the web remotes (9089 agent, 9090 PPT+, 9091 Prompt+, 9093 Timer+),
        /// the apps installed from the launcher (9095 Amaran+, 9096 PTZ+) and the agent's "I'm here" message (UDP 9088). Local network only, never the internet.
        /// The apps rule is its own, so PCs installed before it existed get it on their next update.
        /// </summary>
        public static class Firewall
        {
            const string Tcp = "Production+ remotes", Udp = "Production+ discovery", Apps = "Production+ apps";

            public static bool Present() => Netsh($"show rule name=\"{Tcp}\"") && Netsh($"show rule name=\"{Udp}\"") && Netsh($"show rule name=\"{Apps}\"");

            /// <summary>Needs admin.</summary>
            public static bool Set(bool on)
            {
                Netsh($"delete rule name=\"{Tcp}\""); Netsh($"delete rule name=\"{Udp}\""); Netsh($"delete rule name=\"{Apps}\"");      // no duplicates
                return !on || (Netsh($"add rule name=\"{Tcp}\" dir=in action=allow protocol=TCP localport=9089,9090,9091,9093 remoteip=localsubnet profile=any")
                            && Netsh($"add rule name=\"{Udp}\" dir=in action=allow protocol=UDP localport=9088 remoteip=localsubnet profile=any")
                            && Netsh($"add rule name=\"{Apps}\" dir=in action=allow protocol=TCP localport=9095,9096 remoteip=localsubnet profile=any"));
            }

            /// <summary>Uninstall: one admin prompt to take the rules away again. Declining just leaves them.</summary>
            public static void RemoveElevated()
            {
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "/deps firewall=remove") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
                        p.WaitForExit(30000);
                }
                catch (Win32Exception) { }
            }

            static bool Netsh(string args)
            {
                var exe = Path.Combine(Environment.SystemDirectory, "netsh.exe");
                using (var p = Process.Start(new ProcessStartInfo(exe, "advfirewall firewall " + args) { UseShellExecute = false, CreateNoWindow = true }))
                    return p.WaitForExit(20000) && p.ExitCode == 0;
            }
        }

        static class WinTrust
        {
            [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
            static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WINTRUST_DATA data);

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            struct WINTRUST_FILE_INFO { public uint cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            struct WINTRUST_DATA
            {
                public uint cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData; public uint dwUIChoice; public uint fdwRevocationChecks;
                public uint dwUnionChoice; public IntPtr pFile; public uint dwStateAction; public IntPtr hWVTStateData; public IntPtr pwszURLReference;
                public uint dwProvFlags; public uint dwUIContext; public IntPtr pSignatureSettings;
            }

            static readonly Guid GenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

            public static bool Verify(string path)
            {
                var fi = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)), pcwszFilePath = path };
                IntPtr pFi = Marshal.AllocHGlobal(Marshal.SizeOf(fi));
                try
                {
                    Marshal.StructureToPtr(fi, pFi, false);
                    var d = new WINTRUST_DATA
                    {
                        cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)), dwUIChoice = 2 /* none */, fdwRevocationChecks = 0,
                        dwUnionChoice = 1 /* file */, pFile = pFi, dwStateAction = 0, dwProvFlags = 0x00000010 /* WTD_REVOCATION_CHECK_NONE */,
                    };
                    return WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref d) == 0;
                }
                finally { Marshal.FreeHGlobal(pFi); }
            }
        }
    }
}
