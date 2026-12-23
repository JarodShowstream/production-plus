using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Navigation;
using Microsoft.Win32;

namespace PptSetup
{
    public partial class SetupWindow : Window
    {
        static string Meta(string key) =>
            Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;
        static readonly string AppName = Meta("SetupAppName") ?? "PPT+";
        static readonly string ExeName = Meta("SetupExe") ?? "PptNdi.exe";
        static readonly string ProcName = Path.GetFileNameWithoutExtension(ExeName);
        static readonly string Tagline = Meta("SetupTagline") ?? "";
        static readonly string UninstName = "Uninstall " + AppName + ".exe";
        static readonly string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + (Meta("SetupKey") ?? "PPTPlus");
        const string Publisher = "Showstream";

        // suite mode: several apps, a Start menu folder, closing all of them, optional removal of old standalone installs
        sealed class Shortcut { public string Name, Exe, Desc, Args = "", Icon; }
        static readonly Shortcut[] Shortcuts = (Meta("SetupShortcuts") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split('|')).Where(a => a.Length >= 2).Select(a => new Shortcut { Name = a[0], Exe = a[1], Desc = a.Length > 2 ? a[2] : "", Args = a.Length > 3 ? a[3] : "", Icon = a.Length > 4 ? a[4] : null }).ToArray();
        static readonly string StartFolder = Meta("SetupStartFolder");
        static readonly string[] ProcNames = (Meta("SetupProcs") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        static readonly string[] LegacyKeys = (Meta("SetupLegacy") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        static string StartDir => string.IsNullOrEmpty(StartFolder) ? null : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), StartFolder);
        static string[] AllProcs => ProcNames.Length > 0 ? ProcNames : new[] { ProcName };
        // apps installed later from the launcher (outside the install folder), relative to %LOCALAPPDATA%; the uninstaller removes them too
        static readonly string AppsDir = Meta("SetupAppsDir");
        bool _noClose, _removeOldArg;

        // the suite's background agent for Sentry+: "ProductionPlus.exe --agent"
        static bool HasAgent => ExeName.Equals("ProductionPlus.exe", StringComparison.OrdinalIgnoreCase);
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "ProductionPlusAgent";
        bool _noAgent, _firewall;

        static readonly string Version =
            Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

        static string DefaultDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);
        static string StartMenuLnk =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");
        static string DesktopLnk =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");

        readonly bool _uninstall, _silent;
        readonly string _argDir;
        enum Stage { Options, Working, Done, Failed }
        Stage _stage = Stage.Options;
        string _installedDir;

        public SetupWindow()
        {
            InitializeComponent();
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            _silent = args.Any(a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase));
            _argDir = args.FirstOrDefault(a => a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase))?.Substring(5);
            _noClose = args.Any(a => a.Equals("/noclose", StringComparison.OrdinalIgnoreCase));          // testing: never touch running apps
            _removeOldArg = args.Any(a => a.Equals("/removeold", StringComparison.OrdinalIgnoreCase));
            _noAgent = args.Any(a => a.Equals("/noagent", StringComparison.OrdinalIgnoreCase));   // tests: no start-up entry, no agent, no firewall rules
#if PAYLOAD
            _uninstall = args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase));
#else
            _uninstall = true; // the payload-free build is the uninstaller
#endif
            VersionText.Text = "Version " + Version + " · " + Publisher;
            Title = AppName + " Setup";
            HeadTitle.Text = AppName;
            HeadSub.Text = Tagline;
            ChkLaunch.Content = "Launch " + AppName + " when setup finishes";
            NdiAppName.Text = "";

            if (_uninstall)
            {
                Title = $"Uninstall {AppName}";
                HeadSub.Text = $"Remove {AppName} from this PC";
                PageOptions.Visibility = Visibility.Collapsed;
                PageProgress.Visibility = Visibility.Visible;
                ProgTitle.Text = $"Remove {AppName}?";
                ProgDetail.Text = "Removes the app, its shortcuts and its Apps & features entry. Your settings are kept.";
                Prog.Visibility = Visibility.Collapsed;
                BtnGo.Content = "Uninstall";
            }
            else
            {
                PathBox.Text = _argDir ?? ExistingInstallDir() ?? DefaultDir;
                if (ExistingInstallDir() != null) { BtnGo.Content = "Update"; HeadSub.Text = $"Update {AppName} to version " + Version; }
                if (HasAgent && !_noAgent)
                {
                    AgentNote.Visibility = Visibility.Visible;
                    _firewall = !args.Any(a => a.Equals("/nodeps", StringComparison.OrdinalIgnoreCase));
                }
                var missing = Deps.Missing();
                NdiWarn.Visibility = missing.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                ChkDeps.Content = "Also install " + string.Join(" and ", missing.Select(d => d.Name)) + (missing.Length > 1 ? " (both needed)" : " (needed)");
                ChkDeps.IsChecked = !args.Any(a => a.Equals("/nodeps", StringComparison.OrdinalIgnoreCase));
                var legacy = FoundLegacy();
                if (legacy.Length > 0)
                {
                    ChkRemoveOld.Visibility = Visibility.Visible;
                    ChkRemoveOld.Content = "Also remove the separate " + string.Join(", ", legacy.Select(l => l.name)) + " install" + (legacy.Length > 1 ? "s" : "") + " (settings are kept)";
                    ChkRemoveOld.IsChecked = _removeOldArg;
                }
            }

            if (_silent) Loaded += (s, e) => Go_Click(null, null);
            SourceInitialized += (s, e) =>
            {
                var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                int on = 1;
                DwmSetWindowAttribute(h, 20, ref on, 4); // dark title bar
            };
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

        // ------------------------------------------------------------ helpers
        static string ExistingInstallDir()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RegKey))
            {
                var p = k?.GetValue("InstallLocation") as string;
                return !string.IsNullOrEmpty(p) && File.Exists(Path.Combine(p, ExeName)) ? p : null;
            }
        }

        static bool NdiInstalled()
        {
            foreach (var v in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5" })
            {
                var d = Environment.GetEnvironmentVariable(v, EnvironmentVariableTarget.Machine)
                        ?? Environment.GetEnvironmentVariable(v);
                if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "Processing.NDI.Lib.x64.dll"))) return true;
            }
            return false;
        }

        static void MakeShortcut(string lnk, string target, string workDir, string desc, string args = "", string icon = null)
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic sh = Activator.CreateInstance(t);
            dynamic sc = sh.CreateShortcut(lnk);
            sc.TargetPath = target;
            sc.WorkingDirectory = workDir;
            sc.Arguments = args;
            sc.IconLocation = icon != null ? Path.Combine(workDir, icon) : target + ",0";
            sc.Description = desc;
            sc.Save();
        }

        bool CloseRunningApp()
        {
            if (_noClose) return true;
            var procs = AllProcs.SelectMany(n => Process.GetProcessesByName(n)).ToArray();
            // the agent has no window and nothing to save: stop it without asking (it is started again afterwards)
            var agents = procs.Where(p => HasAgent && p.ProcessName.Equals(ProcName, StringComparison.OrdinalIgnoreCase) && p.MainWindowHandle == IntPtr.Zero).ToArray();
            procs = procs.Except(agents).ToArray();
            void StopAgents() { foreach (var p in agents) try { p.Kill(); p.WaitForExit(4000); } catch { } }
            if (procs.Length == 0) StopAgents();
            if (procs.Length == 0) return true;
            if (!_silent)
            {
                var names = string.Join(", ", procs.Select(p => FriendlyName(p.ProcessName)).Distinct());
                var r = MessageBox.Show(this, $"{names} {(procs.Length > 1 ? "are" : "is")} running and need{(procs.Length > 1 ? "" : "s")} to close first (this stops their NDI outputs).\n\nClose now?",
                    Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (r != MessageBoxResult.OK) return false;
            }
            StopAgents();      // first, or it would report (or restart) the apps closed below
            foreach (var p in procs)
            {
                try { p.CloseMainWindow(); if (!p.WaitForExit(4000)) { p.Kill(); p.WaitForExit(4000); } } catch { }
            }
            return true;
        }

        void Report(double frac, string detail) => Dispatcher.BeginInvoke(new Action(() =>
        {
            Prog.Value = frac; ProgDetail.Text = detail;
        }));

        // ------------------------------------------------------------ UI events
        void Browse_Click(object sender, RoutedEventArgs e)
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = $"Choose where to install {AppName}", SelectedPath = PathBox.Text })
            {
                if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    var p = d.SelectedPath;
                    if (!p.TrimEnd('\\').EndsWith(AppName, StringComparison.OrdinalIgnoreCase)) p = Path.Combine(p, AppName);
                    PathBox.Text = p;
                }
            }
        }

        void Link_Navigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }

        void Cancel_Click(object sender, RoutedEventArgs e) => Close();

        async void Go_Click(object sender, RoutedEventArgs e)
        {
            if (_stage == Stage.Done || _stage == Stage.Failed)
            {
                if (_stage == Stage.Done && !_uninstall && ChkLaunch.IsChecked == true && _installedDir != null)
                {
                    Deps.RefreshEnvironment();
                    try { Process.Start(new ProcessStartInfo(Path.Combine(_installedDir, ExeName)) { WorkingDirectory = _installedDir, UseShellExecute = true }); } catch { }
                }
                Close();
                return;
            }
            if (!CloseRunningApp()) return;

            _stage = Stage.Working;
            BtnGo.IsEnabled = false; BtnCancel.IsEnabled = false;
            PageOptions.Visibility = Visibility.Collapsed;
            PageProgress.Visibility = Visibility.Visible;
            Prog.Visibility = Visibility.Visible;
            ProgTitle.Text = _uninstall ? $"Removing {AppName}…" : $"Installing {AppName}…";

            string error = null;
            try
            {
                if (_uninstall) await Task.Run(() => DoUninstall());
                else
                {
                    var dir = PathBox.Text.Trim();
                    bool desktop = ChkDesktop.IsChecked == true;
                    _removeOld = ChkRemoveOld.Visibility == Visibility.Visible && ChkRemoveOld.IsChecked == true;
                    bool deps = NdiWarn.Visibility == Visibility.Visible && ChkDeps.IsChecked == true;
                    await Task.Run(() => DoInstall(dir, desktop));
                    _depsNote = await Task.Run(() => InstallDeps(deps));
                    if (HasAgent && !_noAgent)
                    {
                        Deps.RefreshEnvironment();
                        try { Process.Start(new ProcessStartInfo(Path.Combine(dir, ExeName), "--agent") { WorkingDirectory = dir, UseShellExecute = true }); } catch { }
                    }
                    _installedDir = dir;
                }
            }
            catch (Exception ex) { error = ex.Message; }

            BtnGo.IsEnabled = true;
            BtnCancel.Visibility = Visibility.Collapsed;
            if (error != null)
            {
                _stage = Stage.Failed;
                ProgTitle.Text = _uninstall ? "Uninstall failed" : "Setup failed";
                ProgDetail.Text = error;
                BtnGo.Content = "Close";
                if (_silent) { Environment.ExitCode = 1; Close(); }
                return;
            }
            _stage = Stage.Done;
            Prog.Value = 1;
            if (_uninstall)
            {
                ProgTitle.Text = $"{AppName} has been removed";
                ProgDetail.Text = $"Thanks for using {AppName}.";
                BtnGo.Content = "Close";
                ScheduleSelfDelete();
            }
            else
            {
                ProgTitle.Text = $"{AppName} is installed";
                ProgDetail.Text = "Find it in the Start menu" + (ChkDesktop.IsChecked == true ? " or on your desktop." : ".");
                if (_depsNote != null) { ProgDetail.Text = _depsNote; ProgDetail.TextWrapping = TextWrapping.Wrap; ProgDetail.TextTrimming = TextTrimming.None; ProgDetail.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xC7, 0x8A)); }
                BtnGo.Content = ChkLaunch.IsChecked == true ? $"Launch {AppName}" : "Finish";
            }
            if (_silent) Close();
        }

        string _depsNote;

        /// <summary>Download, verify and install the missing runtimes (one admin prompt). Returns a note for the user, or null.</summary>
        string InstallDeps(bool runtimes)
        {
            var missing = runtimes ? Deps.Missing() : new Deps.Dep[0];
            bool firewall = _firewall && !Deps.Firewall.Present();
            if (missing.Length == 0 && !firewall) return null;
            var tmp = Path.Combine(Path.GetTempPath(), "ProductionPlusSetup");
            var ready = new System.Collections.Generic.List<(Deps.Dep, string)>();
            var notes = new System.Collections.Generic.List<string>();
            foreach (var d in missing)
            {
                try
                {
                    Report(0.0, "Downloading " + d.Name + "…");
                    ready.Add((d, Deps.Download(d, tmp, f => Report(f, "Downloading " + d.Name + "… " + (int)(f * 100) + "%"))));
                }
                catch (Exception ex) { notes.Add("Couldn't download " + d.Name + " (" + (ex.InnerException?.Message ?? ex.Message) + ")."); }
            }
            if (ready.Count > 0 || firewall)
            {
                Report(1.0, (ready.Count > 0 ? "Installing " + string.Join(" and ", ready.Select(r => r.Item1.Name)) : "Letting other PCs on this network connect") + "… (approve the Windows prompt)");
                var r2 = Deps.InstallElevated(ready, firewall);
                if (r2 != null) notes.Add(r2);
            }
            try { Directory.Delete(tmp, true); } catch { }
            return notes.Count == 0 ? null : AppName + " is installed. " + string.Join(" ", notes);
        }

        // ------------------------------------------------------------ install
        void DoInstall(string dir, bool desktop)
        {
            if (string.IsNullOrWhiteSpace(dir)) throw new Exception("Choose an install folder.");
            dir = Path.GetFullPath(dir);

            // Only clear a folder that is clearly an old install of this app.
            if (Directory.Exists(dir))
            {
                bool ours = File.Exists(Path.Combine(dir, ExeName));
                if (!ours && Directory.EnumerateFileSystemEntries(dir).Any())
                    throw new Exception($"That folder isn't empty. Pick an empty folder or a previous {AppName} install.");
                if (ours)
                {
                    Report(0.02, "Removing the previous version…");
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) TryDelete(f);
                }
            }
            Directory.CreateDirectory(dir);

            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("payload.zip"))
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                var entries = zip.Entries.Where(en => en.Name.Length > 0).ToList();
                long total = entries.Sum(en => en.Length), done = 0;
                foreach (var en in entries)
                {
                    var dest = Path.GetFullPath(Path.Combine(dir, en.FullName));
                    if (!dest.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    en.ExtractToFile(dest, true);
                    done += en.Length;
                    Report(0.05 + 0.85 * done / Math.Max(1, total), en.FullName);
                }
            }

            Report(0.92, "Adding the uninstaller…");
            var uninst = Path.Combine(dir, UninstName);
            using (var s = asm.GetManifestResourceStream("uninstall.exe"))
            using (var f = File.Create(uninst)) s.CopyTo(f);

            Report(0.95, "Creating shortcuts…");
            var exe = Path.Combine(dir, ExeName);
            if (Shortcuts.Length > 0 && StartDir != null)
            {
                Directory.CreateDirectory(StartDir);
                foreach (var old in Directory.GetFiles(StartDir, "*.lnk")) TryDelete(old);   // e.g. an app that moved out of the install
                foreach (var s in Shortcuts) MakeShortcut(Path.Combine(StartDir, s.Name + ".lnk"), Path.Combine(dir, s.Exe), dir, s.Desc, s.Args, s.Icon);
            }
            else MakeShortcut(StartMenuLnk, exe, dir, Tagline);
            if (desktop) MakeShortcut(DesktopLnk, exe, dir, Tagline);
            else TryDelete(DesktopLnk);

            if (_removeOld)
                foreach (var (key, name) in FoundLegacy())
                {
                    Report(0.97, "Removing the separate " + name + " install…");
                    RemoveLegacy(key);
                }

            Report(0.98, "Registering in Apps & features…");
            long kb = new DirectoryInfo(dir).GetFiles("*", SearchOption.AllDirectories).Sum(fi => fi.Length) / 1024;
            using (var k = Registry.CurrentUser.CreateSubKey(RegKey))
            {
                k.SetValue("DisplayName", AppName);
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", Publisher);
                k.SetValue("DisplayIcon", exe + ",0");
                k.SetValue("InstallLocation", dir);
                k.SetValue("UninstallString", "\"" + uninst + "\"");
                k.SetValue("QuietUninstallString", "\"" + uninst + "\" /silent");
                k.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, kb), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            }
            if (HasAgent && !_noAgent)
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue(RunName, "\"" + exe + "\" --agent");
        }

        // ------------------------------------------------------------ uninstall
        string _uninstDir;

        void DoUninstall()
        {
            string dir = ExistingInstallDir()
                         ?? Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!File.Exists(Path.Combine(dir, ExeName)) && !File.Exists(Path.Combine(dir, UninstName)))
                throw new Exception($"Couldn't find the {AppName} install folder.");
            _uninstDir = dir;
            if (HasAgent && !_noAgent)
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) k?.DeleteValue(RunName, false);
                if (!_silent && Deps.Firewall.Present()) { Report(0.05, "Removing the firewall rules… (approve the Windows prompt)"); Deps.Firewall.RemoveElevated(); }
            }

            Report(0.1, "Removing shortcuts…");
            TryDelete(StartMenuLnk);
            TryDelete(DesktopLnk);
            if (StartDir != null && Directory.Exists(StartDir)) { try { Directory.Delete(StartDir, true); } catch { } }

            Report(0.2, "Removing files…");
            var self = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
            for (int i = 0; i < files.Length; i++)
            {
                if (!string.Equals(Path.GetFullPath(files[i]), self, StringComparison.OrdinalIgnoreCase)) TryDelete(files[i]);
                if (i % 10 == 0) Report(0.2 + 0.7 * i / files.Length, Path.GetFileName(files[i]));
            }

            if (!string.IsNullOrEmpty(AppsDir))
            {
                var apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppsDir);
                Report(0.92, "Removing the apps installed from the launcher…");
                try { if (Directory.Exists(apps)) Directory.Delete(apps, true); } catch { }
            }

            Report(0.95, "Removing the Apps & features entry…");
            Registry.CurrentUser.DeleteSubKeyTree(RegKey, false);
        }

        void ScheduleSelfDelete()
        {
            if (_uninstDir == null) return;
            // The uninstaller can't delete itself while running: let cmd finish the job after we exit.
            var cmd = "/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"" + _uninstDir + "\"";
            try { Process.Start(new ProcessStartInfo("cmd.exe", cmd) { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() }); } catch { }
        }

        bool _removeOld;

        static string FriendlyName(string proc)
        {
            var s = Shortcuts.FirstOrDefault(x => string.Equals(Path.GetFileNameWithoutExtension(x.Exe), proc, StringComparison.OrdinalIgnoreCase));
            return s?.Name ?? proc;
        }

        /// <summary>Old standalone installs (their own Apps &amp; features entries) that this suite replaces.</summary>
        static (string key, string name)[] FoundLegacy()
        {
            var list = new System.Collections.Generic.List<(string, string)>();
            foreach (var key in LegacyKeys)
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + key))
                {
                    var name = k?.GetValue("DisplayName") as string;
                    if (name != null && k.GetValue("QuietUninstallString") != null) list.Add((key, name));
                }
            return list.ToArray();
        }

        static void RemoveLegacy(string key)
        {
            string cmd;
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + key))
                cmd = k?.GetValue("QuietUninstallString") as string;
            if (string.IsNullOrEmpty(cmd)) return;
            // "C:\...\Uninstall X.exe" /silent
            int q = cmd.IndexOf('"', 1);
            string exe = cmd.StartsWith("\"") && q > 0 ? cmd.Substring(1, q - 1) : cmd.Split(' ')[0];
            string args = cmd.StartsWith("\"") && q > 0 ? cmd.Substring(q + 1).Trim() : "/silent";
            if (!File.Exists(exe)) return;
            try { using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })) p?.WaitForExit(60000); } catch { }
        }

        static void TryDelete(string f)
        {
            try { if (File.Exists(f)) { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } } catch { }
        }
    }
}
