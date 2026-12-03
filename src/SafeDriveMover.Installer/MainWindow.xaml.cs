using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;

namespace SafeDriveMover.Installer;

public partial class MainWindow : Window
{
    private const string AppName = "SafeDriveMover";
    private const string UninstallRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SafeDriveMover";

    private readonly bool _isUninstall;
    private readonly bool _isUpdateArg;
    private bool _isExistingInstall;
    private bool _finished;

    public static string CurrentVersionString
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "1.1.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public MainWindow(bool isUninstall, bool isUpdateArg = false)
    {
        InitializeComponent();
        DwmHelper.EnableDarkTitleBar(this);

        _isUninstall = isUninstall;
        _isUpdateArg = isUpdateArg;

        HeaderSubtitle.Text = $"Safe C: Drive Space Liberator • Version {CurrentVersionString}";

        if (_isUninstall)
        {
            Title = "Uninstall SafeDriveMover";
            HeaderTitle.Text = "Uninstall SafeDriveMover";
            InstallPanel.Visibility = Visibility.Collapsed;
            UninstallPanel.Visibility = Visibility.Visible;
            ActionBtn.Content = "Uninstall";
            return;
        }

        var (existingDir, existingVer) = DetectExistingInstall();
        if (!string.IsNullOrEmpty(existingDir))
        {
            _isExistingInstall = true;
            InstallPathBox.Text = existingDir;
            Title = "Update SafeDriveMover";
            HeaderTitle.Text = "Update SafeDriveMover";
            HeaderSubtitle.Text = !string.IsNullOrEmpty(existingVer) && existingVer != CurrentVersionString
                ? $"Upgrading v{existingVer} → v{CurrentVersionString}"
                : $"In-Place Update / Repair • Version {CurrentVersionString}";
            UpdateBanner.Visibility = Visibility.Visible;
            UpdateBannerText.Text = $"Existing installation detected at {existingDir}. Updating preserves all moved programs, NTFS junctions, and history.";
            ActionBtn.Content = "Update Now";
        }
        else
        {
            InstallPathBox.Text = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                AppName);
        }

        if (_isUpdateArg)
        {
            Loaded += async (_, _) =>
            {
                ActionBtn.IsEnabled = false;
                CancelBtn.IsEnabled = false;
                try
                {
                    await PerformInstallAsync();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"Update failed: {ex.Message}", "Update Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    ActionBtn.IsEnabled = true;
                    CancelBtn.IsEnabled = true;
                }
            };
        }
    }

    public static (string? InstallDir, string? Version) DetectExistingInstall()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallRegKey);
            if (key is null) return (null, null);
            string? dir = key.GetValue("InstallLocation") as string;
            string? ver = key.GetValue("DisplayVersion") as string;
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                return (dir, ver);
        }
        catch { }
        return (null, null);
    }

    public static async Task RunHeadlessInstallOrUpdateAsync(bool isUpdate)
    {
        var (existingDir, _) = DetectExistingInstall();
        string targetDir = !string.IsNullOrWhiteSpace(existingDir)
            ? existingDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);

        await Task.Run(() => ExecuteInstallCore(targetDir, createDesktop: !isUpdate, createStartMenu: true));
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Choose Installation Folder",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };
        if (dlg.ShowDialog(this) == true)
        {
            string picked = dlg.FolderName;
            if (!picked.EndsWith(AppName, StringComparison.OrdinalIgnoreCase))
                picked = Path.Combine(picked, AppName);
            InstallPathBox.Text = picked;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private async void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            Close();
            return;
        }

        ActionBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;

        try
        {
            if (_isUninstall)
                await PerformUninstallAsync();
            else
                await PerformInstallAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Operation failed: {ex.Message}", "Setup Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            ActionBtn.IsEnabled = true;
            CancelBtn.IsEnabled = true;
        }
    }

    private async Task PerformInstallAsync()
    {
        string targetDir = InstallPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
            throw new InvalidOperationException("Please specify a valid installation folder.");

        InstallProgress.Visibility = Visibility.Visible;
        InstallProgress.Value = 20;
        StatusText.Text = _isExistingInstall
            ? "Closing running SafeDriveMover and preparing update..."
            : "Closing any running SafeDriveMover instances...";

        bool createDesktop = DesktopShortcutCheck.IsChecked == true;
        bool createStartMenu = StartMenuShortcutCheck.IsChecked == true;

        await Task.Run(() => ExecuteInstallCore(targetDir, createDesktop, createStartMenu));

        InstallProgress.Value = 100;
        StatusText.Text = _isExistingInstall ? "Update complete!" : "Installation complete!";
        _finished = true;
        ActionBtn.Content = "Finish";
        ActionBtn.IsEnabled = true;

        string mainExe = Path.Combine(targetDir, "SafeDriveMover.exe");
        if (LaunchAfterCheck.IsChecked == true && File.Exists(mainExe))
        {
            Process.Start(new ProcessStartInfo(mainExe) { UseShellExecute = true });
            Close();
        }
    }

    private static void ExecuteInstallCore(string targetDir, bool createDesktop, bool createStartMenu)
    {
        CloseRunningApp();
        Directory.CreateDirectory(targetDir);

        using Stream? zipStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SafeDriveMoverPayload.zip")
            ?? throw new InvalidOperationException("Embedded payload SafeDriveMoverPayload.zip not found.");

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        archive.ExtractToDirectory(targetDir, overwriteFiles: true);

        string? selfExe = Environment.ProcessPath;
        string uninstallExePath = Path.Combine(targetDir, "Uninstall.exe");
        if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe) &&
            !Path.GetFullPath(selfExe).Equals(Path.GetFullPath(uninstallExePath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(selfExe, uninstallExePath, overwrite: true);
        }

        string mainExe = Path.Combine(targetDir, "SafeDriveMover.exe");

        if (createDesktop)
        {
            string desktopLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                $"{AppName}.lnk");
            ShortcutHelper.CreateShortcut(desktopLnk, mainExe, targetDir,
                "Safely relocate programs and large files off C: drive");
        }

        if (createStartMenu)
        {
            string startMenuLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                AppName,
                $"{AppName}.lnk");
            ShortcutHelper.CreateShortcut(startMenuLnk, mainExe, targetDir,
                "Safely relocate programs and large files off C: drive");
        }

        long sizeKb = Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories)
            .Sum(f => new FileInfo(f).Length) / 1024;

        using var key = Registry.LocalMachine.CreateSubKey(UninstallRegKey);
        key.SetValue("DisplayName", AppName);
        key.SetValue("DisplayVersion", CurrentVersionString);
        key.SetValue("Publisher", "SafeDriveMover");
        key.SetValue("InstallLocation", targetDir);
        key.SetValue("DisplayIcon", mainExe);
        key.SetValue("UninstallString", $"\"{uninstallExePath}\" /uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Max(1, sizeKb), RegistryValueKind.DWord);
    }

    private async Task PerformUninstallAsync()
    {
        UninstallStatusText.Text = "Removing SafeDriveMover...";
        string? installDir = null;

        await Task.Run(() =>
        {
            CloseRunningApp();

            using (var key = Registry.LocalMachine.OpenSubKey(UninstallRegKey))
            {
                installDir = key?.GetValue("InstallLocation") as string;
            }
            installDir ??= AppContext.BaseDirectory.TrimEnd('\\');

            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false); } catch { }

            string desktopLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                $"{AppName}.lnk");
            if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

            string startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                AppName);
            if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, recursive: true);

            string mainExe = Path.Combine(installDir, "SafeDriveMover.exe");
            if (File.Exists(mainExe)) File.Delete(mainExe);
        });

        UninstallStatusText.Text = "Uninstallation complete. Moved programs and data were preserved.";
        _finished = true;
        ActionBtn.Content = "Close";
        ActionBtn.IsEnabled = true;

        if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
        {
            string cmd = $"/c ping 127.0.0.1 -n 3 > nul & rd /s /q \"{installDir}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", cmd)
            {
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false
            });
        }
    }

    private static void CloseRunningApp()
    {
        foreach (var p in Process.GetProcessesByName("SafeDriveMover"))
        {
            try
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }
}
