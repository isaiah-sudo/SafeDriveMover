using System.ComponentModel;
using System.Windows;
using SafeDriveMover.App.Helpers;
using SafeDriveMover.Core.Models;

namespace SafeDriveMover.App.Dialogs;

public partial class MoveProgressDialog : Window
{
    private readonly CancellationTokenSource _cts = new();
    private bool _completed;

    public CancellationToken CancellationToken => _cts.Token;

    public MoveProgressDialog(string title, int totalItems)
    {
        InitializeComponent();
        DwmHelper.EnableDarkTitleBar(this);
        TitleText.Text = title;
        BatchText.Text = totalItems > 1 ? $"Item 1 of {totalItems}" : "Processing 1 item";
    }

    public void UpdateBatch(int currentIndex, int totalItems, string itemName)
    {
        Dispatcher.Invoke(() =>
        {
            TitleText.Text = $"{itemName}";
            BatchText.Text = $"Item {currentIndex} of {totalItems}";
        });
    }

    public void ReportProgress(MoveProgress p, int itemIndex = 1, int totalItems = 1)
    {
        Dispatcher.Invoke(() =>
        {
            StageText.Text = p.Stage;
            StageProgressBar.Value = p.StagePercent;
            double batchOverall = ((itemIndex - 1) + (p.OverallPercent / 100.0)) / Math.Max(1, totalItems) * 100.0;
            OverallProgressBar.Value = Math.Clamp(batchOverall, 0, 100);
            OverallPctText.Text = $"{OverallProgressBar.Value:0}%";
            CurrentFileText.Text = string.IsNullOrWhiteSpace(p.CurrentFile) ? p.Message : p.CurrentFile;
            StatusMessageText.Text = p.Message;
            SpeedText.Text = p.SpeedBytesPerSecond > 1024
                ? $"{ScanItem.FormatBytes((long)p.SpeedBytesPerSecond)}/s"
                : string.Empty;
        });
    }

    public void MarkCompleted()
    {
        _completed = true;
        Dispatcher.Invoke(Close);
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        CancelBtn.IsEnabled = false;
        CancelBtn.Content = "Rolling back safely...";
        _cts.Cancel();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_completed)
        {
            e.Cancel = true;
            CancelBtn_Click(this, new RoutedEventArgs());
        }
    }
}
