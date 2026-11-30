using System.Windows;

namespace ProductionPlus;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Showstream.Theming.ThemeManager.Init(this);
        base.OnStartup(e);
    }
}
