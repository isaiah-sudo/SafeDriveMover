using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SafeDriveMover.App.Dialogs;
using SafeDriveMover.App.Helpers;
using SafeDriveMover.Core.Models;
using SafeDriveMover.Core.Native;
using SafeDriveMover.Core.Services;

namespace SafeDriveMover.App;

public partial class MainWindow : Window
{
    private readonly TransactionStore _store = new();
    private readonly SafetyAnalyzer _analyzer = new();
    private readonly DriveScanner _scanner = new();
    private readonly SafeMoveEngine _engine;
    private readonly HealthChecker _healthChecker;

    private List<ScanItem> _allScannedItems = [];
    private CancellationTokenSource? _scanCts;
    private bool _hasInitialScanned;
    private string _activeSafetyFilter = "All";
    private string _sortField = "Safety";
    private bool _sortDescending = false;

    public MainWindow()
    {
        InitializeComponent();
        DwmHelper.EnableDarkTitleBar(this);

        _engine = new SafeMoveEngine(_store);
        _healthChecker = new HealthChecker(_store);
        _store.LogWritten += line => Dispatcher.Invoke(() =>
        {
            LogTextBox.AppendText(line + Environment.NewLine);
            LogTextBox.ScrollToEnd();
        });

        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver is not null)
            VersionText.Text = $"v{ver.Major}.{ver.Minor}.{ver.Build}";

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateAdminBadge();
        RefreshDriveCards();
        RefreshMovedItems();
        RefreshDiagnostics();

        var incomplete = _engine.GetIncompleteTransactions();
        if (incomplete.Count > 0)
        {
            var res = MessageBox.Show(this,
                $"SafeDriveMover detected {incomplete.Count} interrupted move transaction(s) from a previous session.\n\nWould you like to automatically recover and restore safety now?",
                "Crash Recovery Available", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res == MessageBoxResult.Yes)
            {
                int fixedCount = await _engine.RecoverIncompleteTransactionsAsync();
                MessageBox.Show(this, $"Successfully recovered {fixedCount} transaction(s).", "Recovery Complete",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                RefreshDriveCards();
                RefreshMovedItems();
                RefreshDiagnostics();
            }
        }

        if (!_hasInitialScanned)
        {
            _hasInitialScanned = true;
            await RunAutoScanAsync();
        }
    }

    private void UpdateAdminBadge()
    {
        bool isAdmin = AclHelper.IsRunningAsAdministrator();
        AdminBadgeText.Text = isAdmin ? "Administrator Mode" : "Standard User (Limited)";
        if (!isAdmin)
        {
            AdminBadge.Background = new SolidColorBrush(Color.FromRgb(58, 40, 18));   // #3A2812
            AdminBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(107, 69, 23)); // #6B4517
            AdminBadgeDot.Fill = new SolidColorBrush(Color.FromRgb(251, 191, 36));    // #FBBF24
            AdminBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(253, 230, 138)); // #FDE68A
        }
    }

    private void RefreshDriveCards()
    {
        var drives = DriveScanner.GetDrives(@"C:\");
        var cDrive = drives.FirstOrDefault(d => d.DriveLetter.StartsWith("C:", StringComparison.OrdinalIgnoreCase));
        if (cDrive is not null)
        {
            CDriveMainText.Text = $"C:\\ — {ScanItem.FormatBytes(cDrive.UsedBytes)} used of {ScanItem.FormatBytes(cDrive.TotalBytes)}";
            CDriveFreeText.Text = $"{ScanItem.FormatBytes(cDrive.FreeBytes)} free";
            CDriveProgress.Value = cDrive.UsedPercent;
            CDrivePctText.Text = $"{cDrive.UsedPercent:0}% used";

            Color barColor = cDrive.UsedPercent >= 85
                ? Color.FromRgb(248, 113, 113) // #F87171
                : cDrive.UsedPercent >= 70
                    ? Color.FromRgb(251, 191, 36) // #FBBF24
                    : Color.FromRgb(74, 222, 128); // #4ADE80
            CDriveProgress.Foreground = new SolidColorBrush(barColor);
        }

        var validTargets = drives.Where(d => d.IsValidTarget).ToList();
        var prevSelected = (TargetDriveCombo.SelectedItem as DriveStatus)?.DriveLetter;
        TargetDriveCombo.ItemsSource = validTargets;

        if (validTargets.Count > 0)
        {
            var match = validTargets.FirstOrDefault(d => d.DriveLetter == prevSelected) ?? validTargets[0];
            TargetDriveCombo.SelectedItem = match;
            TargetDriveInfoText.Text = $"{validTargets.Count} valid local NTFS drive(s) ready • FAT32/USB hidden for safety";
        }
        else
        {
            TargetDriveInfoText.Text = "No secondary fixed NTFS drives found. Connect or format an NTFS drive to move programs.";
        }

        UpdateSelectionSummary();
    }

    private async Task RunAutoScanAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        ScanBtn.IsEnabled = false;
        ScanEmptyOverlay.Visibility = Visibility.Visible;
        ScanStatusTitle.Text = "Auto-Scanning C: Drive...";
        ScanStatusDetail.Text = "Discovering programs, games, developer caches, and large files...";

        long minBytes = GetSelectedMinSizeBytes();
        var progress = new Progress<string>(msg => ScanStatusDetail.Text = msg);

        try
        {
            _allScannedItems = await _scanner.ScanDriveAsync(@"C:\", minBytes, progress, ct);
            UpdateFilterPillCounts();
            ApplyScanFilters();
            _store.Log($"Auto-scan completed: found {_allScannedItems.Count} item(s) >= {ScanItem.FormatBytes(minBytes)}.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _store.Log($"Scan error: {ex.Message}");
            MessageBox.Show(this, $"Scan failed: {ex.Message}", "Scan Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ScanEmptyOverlay.Visibility = Visibility.Collapsed;
            ScanBtn.IsEnabled = true;
            UpdateSelectionSummary();
        }
    }

    private long GetSelectedMinSizeBytes()
    {
        if (MinSizeCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int mb))
            return mb * 1024L * 1024L;
        return 50L * 1024L * 1024L;
    }

    private void UpdateFilterPillCounts()
    {
        if (PillAll is null) return;
        int total = _allScannedItems.Count;
        int safe = _allScannedItems.Count(i => i.SafetyLevel == SafetyLevel.Safe);
        int caution = _allScannedItems.Count(i => i.SafetyLevel == SafetyLevel.Caution);
        int blocked = _allScannedItems.Count(i => i.SafetyLevel == SafetyLevel.Blocked);

        PillAll.Content = $"All ({total})";
        PillSafe.Content = $"Safe ({safe})";
        PillCaution.Content = $"Caution ({caution})";
        PillBlocked.Content = $"Blocked ({blocked})";

        long safeBytes = _allScannedItems.Where(i => i.SafetyLevel == SafetyLevel.Safe).Sum(i => i.SizeBytes);
        if (ScanListView.SelectedItem is null)
        {
            DetailTitle.Text = $"{safe} Safe item(s) totaling {ScanItem.FormatBytes(safeBytes)} can be moved immediately.";
            DetailReasons.Text = "Select any row above to inspect its full safety analysis, file count, and automatic fixes.";
            DetailAutoFixBox.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyScanFilters()
    {
        string search = SearchBox.Text?.Trim() ?? string.Empty;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(search) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = string.IsNullOrEmpty(search) ? Visibility.Collapsed : Visibility.Visible;

        IEnumerable<ScanItem> query = _allScannedItems;

        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(i =>
                i.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                i.Path.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                i.DisplayCategory.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        query = _activeSafetyFilter switch
        {
            "Safe" => query.Where(i => i.SafetyLevel == SafetyLevel.Safe),
            "Caution" => query.Where(i => i.SafetyLevel == SafetyLevel.Caution),
            "Blocked" => query.Where(i => i.SafetyLevel == SafetyLevel.Blocked),
            _ => query
        };

        query = (_sortField, _sortDescending) switch
        {
            ("Size", false) => query.OrderBy(i => i.SizeBytes),
            ("Size", true) => query.OrderByDescending(i => i.SizeBytes),
            ("Name", false) => query.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("Name", true) => query.OrderByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("Safety", true) => query.OrderByDescending(i => i.SafetyLevel).ThenByDescending(i => i.SizeBytes),
            _ => query.OrderBy(i => i.SafetyLevel).ThenByDescending(i => i.SizeBytes)
        };

        ScanListView.ItemsSource = query.ToList();
    }

    private void UpdateSelectionSummary()
    {
        var selected = _allScannedItems.Where(i => i.IsSelected).ToList();
        long totalBytes = selected.Sum(i => i.SizeBytes);

        SelectionSummaryText.Text = $"{selected.Count} item(s) selected • {ScanItem.FormatBytes(totalBytes)} will be freed on C:";
        CDrivePreviewText.Text = selected.Count > 0 ? $"+{ScanItem.FormatBytes(totalBytes)} after move" : string.Empty;

        var targetDrive = TargetDriveCombo.SelectedItem as DriveStatus;
        MoveSelectedBtn.IsEnabled = selected.Count > 0 && targetDrive is not null;

        if (targetDrive is not null)
        {
            TargetFolderText.Text = $"Folder: {targetDrive.DriveLetter}SafeDriveMover";
        }
    }

    private void RefreshMovedItems()
    {
        var items = _healthChecker.CheckAll();
        MovedListView.ItemsSource = items;
        long totalFreed = items.Sum(i => i.SizeBytes);
        int healthy = items.Count(i => i.LastHealthStatus == HealthStatus.Healthy);
        MovedSummaryText.Text = $"{items.Count} item(s) relocated • {ScanItem.FormatBytes(totalFreed)} freed on C: • {healthy}/{items.Count} healthy";

        MovedCountBadge.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MovedCountBadgeText.Text = items.Count.ToString();
    }

    private void RefreshDiagnostics()
    {
        var incomplete = _engine.GetIncompleteTransactions();
        RecoveryStatusText.Text = incomplete.Count == 0
            ? "All transactions clean — no interrupted moves detected."
            : $"{incomplete.Count} incomplete transaction(s) detected and ready for safe rollback.";
        RecoverBtn.IsEnabled = incomplete.Count > 0;

        RecoveryCountBadge.Visibility = incomplete.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecoveryCountBadgeText.Text = incomplete.Count.ToString();

        var drives = DriveScanner.GetDrives(@"C:\");
        var sb = new StringBuilder();
        sb.AppendLine($"App Version              : {VersionText.Text}");
        sb.AppendLine($"Administrator Privileges : {(AclHelper.IsRunningAsAdministrator() ? "YES" : "NO")}");
        sb.AppendLine($"Metadata & Journal Dir   : {_store.DataDirectory}");
        sb.AppendLine($"Relocated Items Tracked  : {_store.LoadMovedItems().Count}");
        sb.AppendLine($"Journal Entries          : {_store.LoadJournal().Count}");
        sb.AppendLine();
        sb.AppendLine("Detected Drives:");
        foreach (var d in drives)
        {
            string status = d.IsValidTarget ? "VALID TARGET (NTFS Fixed)" : d.InvalidReason ?? "Unavailable";
            sb.AppendLine($"  {d.DriveLetter,-4} {d.FileSystem,-6} Free: {ScanItem.FormatBytes(d.FreeBytes),10}  — {status}");
        }
        DiagnosticsText.Text = sb.ToString();
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageScan is null) return;
        PageScan.Visibility = NavScan.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageMoved.Visibility = NavMoved.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageRecovery.Visibility = NavRecovery.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLogs.Visibility = NavLogs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavMoved.IsChecked == true) RefreshMovedItems();
        if (NavRecovery.IsChecked == true) RefreshDiagnostics();
    }

    private async void ScanBtn_Click(object sender, RoutedEventArgs e) => await RunAutoScanAsync();

    private void RefreshDrives_Click(object sender, RoutedEventArgs e) => RefreshDriveCards();

    private void TargetDriveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionSummary();

    private void FilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyScanFilters();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void FilterPill_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _activeSafetyFilter = (sender as RadioButton)?.Tag?.ToString() ?? "All";
        ApplyScanFilters();
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        string clicked = (sender as Button)?.Tag?.ToString() ?? "Safety";
        if (_sortField == clicked)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortField = clicked;
            _sortDescending = clicked == "Size";
        }

        string arrow = _sortDescending ? " ▾" : " ▴";
        SortSafetyBtn.Content = _sortField == "Safety" ? "Safety" + arrow : "Safety";
        SortSizeBtn.Content = _sortField == "Size" ? "Size" + arrow : "Size";
        SortNameBtn.Content = _sortField == "Name" ? "Name" + arrow : "Name";

        var activeBrush = (Brush)FindResource("TextPrimaryBrush");
        var inactiveBrush = (Brush)FindResource("TextSecondaryBrush");
        SortSafetyBtn.Foreground = _sortField == "Safety" ? activeBrush : inactiveBrush;
        SortSizeBtn.Foreground = _sortField == "Size" ? activeBrush : inactiveBrush;
        SortNameBtn.Foreground = _sortField == "Name" ? activeBrush : inactiveBrush;
        SortSafetyBtn.FontWeight = _sortField == "Safety" ? FontWeights.SemiBold : FontWeights.Normal;
        SortSizeBtn.FontWeight = _sortField == "Size" ? FontWeights.SemiBold : FontWeights.Normal;
        SortNameBtn.FontWeight = _sortField == "Name" ? FontWeights.SemiBold : FontWeights.Normal;

        ApplyScanFilters();
    }

    private async void MinSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _hasInitialScanned) await RunAutoScanAsync();
    }

    private void ItemCheck_Changed(object sender, RoutedEventArgs e) => UpdateSelectionSummary();

    private void ScanListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ScanListView.SelectedItem is not ScanItem item)
        {
            UpdateFilterPillCounts();
            return;
        }

        DetailTitle.Text = $"{item.Name} ({item.DisplayCategory} • {item.SizeFormatted} • {item.FileCount:N0} files) — {item.SafetyLevel}";
        DetailReasons.Text = string.Join("  •  ", item.SafetyReasons);
        if (item.AutoFixActions.Count > 0)
        {
            DetailAutoFix.Text = string.Join("\n", item.AutoFixActions);
            DetailAutoFixBox.Visibility = Visibility.Visible;
        }
        else
        {
            DetailAutoFix.Text = string.Empty;
            DetailAutoFixBox.Visibility = Visibility.Collapsed;
        }
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select a Folder on C: to Analyze & Move",
            InitialDirectory = @"C:\"
        };
        if (dlg.ShowDialog(this) != true) return;

        var analyzed = _analyzer.AnalyzePath(dlg.FolderName);
        if (analyzed.CanSelect) analyzed.IsSelected = true;

        _allScannedItems.RemoveAll(i => i.Path.Equals(analyzed.Path, StringComparison.OrdinalIgnoreCase));
        _allScannedItems.Insert(0, analyzed);
        UpdateFilterPillCounts();
        ApplyScanFilters();
        ScanListView.SelectedItem = analyzed;
        UpdateSelectionSummary();
    }

    private void AddFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a Large File on C: to Analyze & Move",
            InitialDirectory = @"C:\"
        };
        if (dlg.ShowDialog(this) != true) return;

        var analyzed = _analyzer.AnalyzePath(dlg.FileName, ItemKind.LargeFile);
        if (analyzed.CanSelect) analyzed.IsSelected = true;

        _allScannedItems.RemoveAll(i => i.Path.Equals(analyzed.Path, StringComparison.OrdinalIgnoreCase));
        _allScannedItems.Insert(0, analyzed);
        UpdateFilterPillCounts();
        ApplyScanFilters();
        ScanListView.SelectedItem = analyzed;
        UpdateSelectionSummary();
    }

    private void SelectSafe_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _allScannedItems)
        {
            item.IsSelected = item.SafetyLevel == SafetyLevel.Safe && item.CanSelect;
        }
        UpdateSelectionSummary();
    }

    private async void MoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _allScannedItems.Where(i => i.IsSelected).ToList();
        var targetDrive = TargetDriveCombo.SelectedItem as DriveStatus;
        if (selected.Count == 0 || targetDrive is null) return;

        var options = new MoveOptions
        {
            TargetDriveRoot = targetDrive.DriveLetter,
            VerifySha256 = OptVerifySha.IsChecked == true,
            AutoCloseLockingApps = OptAutoFix.IsChecked == true,
            AutoManageServices = OptAutoFix.IsChecked == true,
            AutoRelaunchClosedApps = OptAutoFix.IsChecked == true,
            DelayDeleteBackup = OptVerifyFirst.IsChecked == true
        };

        var confirm = new ConfirmMoveDialog(selected, targetDrive, options) { Owner = this };
        if (confirm.ShowDialog() != true) return;

        var progressDlg = new MoveProgressDialog("Relocating Safely Off C:", selected.Count) { Owner = this };
        progressDlg.Show();

        int succeeded = 0;
        var errors = new List<string>();

        try
        {
            for (int idx = 0; idx < selected.Count; idx++)
            {
                if (progressDlg.CancellationToken.IsCancellationRequested) break;
                var item = selected[idx];
                progressDlg.UpdateBatch(idx + 1, selected.Count, item.Name);

                var prog = new Progress<MoveProgress>(p => progressDlg.ReportProgress(p, idx + 1, selected.Count));
                try
                {
                    await _engine.MoveAsync(item, options, prog, progressDlg.CancellationToken);
                    succeeded++;
                }
                catch (OperationCanceledException)
                {
                    errors.Add($"{item.Name}: Cancelled by user (rolled back cleanly).");
                    break;
                }
                catch (Exception ex)
                {
                    errors.Add($"{item.Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            progressDlg.MarkCompleted();
        }

        RefreshDriveCards();
        RefreshMovedItems();
        await RunAutoScanAsync();

        if (errors.Count == 0)
        {
            MessageBox.Show(this,
                $"Successfully moved {succeeded} item(s) off C: with full verification and transparent NTFS links!",
                "SafeMove Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(this,
                $"Moved {succeeded} item(s). Issues (safely rolled back):\n\n" + string.Join("\n", errors),
                "SafeMove Finished with Rollbacks", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void VerifyAllMoved_Click(object sender, RoutedEventArgs e)
    {
        var items = _store.LoadMovedItems();
        int repaired = 0;
        foreach (var item in items)
        {
            if (_healthChecker.CheckOne(item) == HealthStatus.LinkMissing)
            {
                if (_healthChecker.AutoRepair(item))
                    repaired++;
            }
        }
        RefreshMovedItems();
        MessageBox.Show(this,
            repaired > 0
                ? $"Health check complete. Auto-repaired {repaired} missing NTFS link(s)."
                : "Health check complete. All moved items checked.",
            "Health Check", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ConfirmFreeBackup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not MoveRecord record) return;
        await _engine.FinalizeDeferredBackupAsync(record);
        RefreshDriveCards();
        RefreshMovedItems();
    }

    private void AutoRepairOne_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not MoveRecord record) return;
        bool ok = _healthChecker.AutoRepair(record);
        RefreshMovedItems();
        MessageBox.Show(this,
            ok ? $"Link for '{record.Name}' is healthy." : $"Could not auto-repair: {record.LastHealthDetail}",
            "Link Repair", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void RestoreOne_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not MoveRecord record) return;
        var res = MessageBox.Show(this,
            $"Restore '{record.Name}' ({record.SizeFormatted}) back to its real location on C:?\n\n{record.TargetPath} → {record.SourcePath}",
            "Confirm Restore to C:", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res != MessageBoxResult.Yes) return;

        var progressDlg = new MoveProgressDialog($"Restoring {record.Name} to C:", 1) { Owner = this };
        progressDlg.Show();

        try
        {
            var prog = new Progress<MoveProgress>(p => progressDlg.ReportProgress(p, 1, 1));
            await _engine.RestoreAsync(record, new MoveOptions(), prog, progressDlg.CancellationToken);
            progressDlg.MarkCompleted();
            RefreshDriveCards();
            RefreshMovedItems();
            MessageBox.Show(this, $"'{record.Name}' has been safely restored to C:.", "Restore Complete",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            progressDlg.MarkCompleted();
            MessageBox.Show(this, $"Restore failed (safely rolled back): {ex.Message}", "Restore Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenMovedTarget_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not MoveRecord record) return;
        try
        {
            string? dir = Directory.Exists(record.TargetPath) ? record.TargetPath : Path.GetDirectoryName(record.TargetPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private async void RecoverBtn_Click(object sender, RoutedEventArgs e)
    {
        int count = await _engine.RecoverIncompleteTransactionsAsync();
        RefreshDriveCards();
        RefreshMovedItems();
        RefreshDiagnostics();
        MessageBox.Show(this, $"Recovered {count} transaction(s).", "Recovery Complete",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void UpdateApp_Click(object sender, RoutedEventArgs e)
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "SafeDriveMover-Setup.exe"),
            Path.Combine(downloads, "SafeDriveMover-Setup.exe")
        ];

        string? setupExe = candidates.FirstOrDefault(File.Exists);
        if (setupExe is null)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select SafeDriveMover-Setup.exe to Update",
                Filter = "SafeDriveMover Setup (*.exe)|SafeDriveMover-Setup*.exe;*.exe",
                InitialDirectory = Directory.Exists(downloads) ? downloads : AppContext.BaseDirectory
            };
            if (dlg.ShowDialog(this) != true) return;
            setupExe = dlg.FileName;
        }
        else
        {
            var confirm = MessageBox.Show(this,
                $"Found installer:\n{setupExe}\n\nRun in-place update now? All moved programs and junctions will stay intact.",
                "Update SafeDriveMover", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(setupExe, "/update") { UseShellExecute = true });
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not launch updater: {ex.Message}", "Update Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_store.LogsDirectory}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e) => LogTextBox.Clear();
}
