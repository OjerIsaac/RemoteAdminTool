using System.Windows;

namespace RemoteAdminTool.Viewer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Viewer update check runs after authenticated login inside MainWindow using the user's AdminToken
        // (zero global HostToken compiled into Viewer.exe).
    }
}
