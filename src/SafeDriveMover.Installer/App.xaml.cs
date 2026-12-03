using System.Windows;

namespace SafeDriveMover.Installer;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool isUninstall = e.Args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-uninstall", StringComparison.OrdinalIgnoreCase));
        bool isUpdate = e.Args.Any(a => a.Equals("/update", StringComparison.OrdinalIgnoreCase) ||
                                        a.Equals("-update", StringComparison.OrdinalIgnoreCase));
        bool isSilent = e.Args.Any(a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase) ||
                                        a.Equals("-silent", StringComparison.OrdinalIgnoreCase));

        if (isSilent && !isUninstall)
        {
            try
            {
                await Installer.MainWindow.RunHeadlessInstallOrUpdateAsync(isUpdate);
                Shutdown(0);
            }
            catch
            {
                Shutdown(1);
            }
            return;
        }

        var win = new MainWindow(isUninstall, isUpdate);
        win.Show();
    }
}
