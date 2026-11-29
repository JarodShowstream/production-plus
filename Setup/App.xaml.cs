using System;
using System.Windows;

namespace PptSetup
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // elevated helper: install the downloaded runtimes, then quit (see Deps.InstallElevated)
            if (e.Args.Length > 0 && e.Args[0].Equals("/deps", StringComparison.OrdinalIgnoreCase))
            {
                int failures = Deps.RunElevated(e.Args);
                Shutdown(failures);
                return;
            }
            base.OnStartup(e);
            new SetupWindow().Show();
        }
    }
}
