using System.IO;
using System.Windows;
using SafeDriveMover.App.Helpers;
using SafeDriveMover.Core.Models;

namespace SafeDriveMover.App.Dialogs;

public partial class ConfirmMoveDialog : Window
{
    public sealed class ConfirmItemRow
    {
        public string Name { get; init; } = string.Empty;
        public SafetyLevel SafetyLevel { get; init; }
        public string SizeFormatted { get; init; } = string.Empty;
        public string RouteDescription { get; init; } = string.Empty;
        public string? AutoFixNote { get; init; }
    }

    private readonly bool _hasCaution;

    public ConfirmMoveDialog(List<ScanItem> items, DriveStatus targetDrive, MoveOptions options)
    {
        InitializeComponent();
        DwmHelper.EnableDarkTitleBar(this);

        long totalBytes = items.Sum(i => i.SizeBytes);
        long freeAfter = Math.Max(0, targetDrive.FreeBytes - totalBytes);

        SubtitleText.Text = options.VerifySha256
            ? "Every file will be copied, 100% SHA-256 verified, and linked via transparent NTFS Junction/Symlink before freeing C: space."
            : "Every file will be copied, size-verified, and linked via transparent NTFS Junction/Symlink before freeing C: space.";

        TotalSizeText.Text = ScanItem.FormatBytes(totalBytes);
        TargetDriveText.Text = $"{targetDrive.DriveLetter.TrimEnd('\\')} ({targetDrive.FileSystem})";
        TargetAfterText.Text = ScanItem.FormatBytes(freeAfter);

        string driveRoot = targetDrive.DriveLetter;
        string sourceRoot = Path.GetPathRoot(items[0].Path) ?? @"C:\";

        var rows = items.Select(i =>
        {
            string rel = i.Path[sourceRoot.Length..].TrimStart('\\');
            string dst = Path.Combine(driveRoot, options.TargetBaseFolderName, rel);

            var notes = new List<string>();
            if (i.LockingProcesses.Count > 0)
                notes.Add($"Will close & relaunch {i.LockingProcesses.Count} app(s)");
            if (i.RelatedServices.Count > 0)
                notes.Add($"Will stop & restart {i.RelatedServices.Count} service(s)");

            return new ConfirmItemRow
            {
                Name = i.Name,
                SafetyLevel = i.SafetyLevel,
                SizeFormatted = i.SizeFormatted,
                RouteDescription = $"{i.Path}  →  {dst}",
                AutoFixNote = notes.Count > 0 ? "Auto-Fix: " + string.Join("; ", notes) : null
            };
        }).ToList();

        ItemsList.ItemsSource = rows;

        _hasCaution = items.Any(i => i.SafetyLevel == SafetyLevel.Caution);
        if (_hasCaution)
        {
            CautionPanel.Visibility = Visibility.Visible;
        }
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_hasCaution && CautionConfirmCheck.IsChecked != true)
        {
            MessageBox.Show(this, "Please confirm the Caution notice before starting.", "Confirmation Required",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
