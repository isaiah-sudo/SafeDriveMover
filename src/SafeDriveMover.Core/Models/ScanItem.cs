using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SafeDriveMover.Core.Models;

public sealed class ProcessLockInfo
{
    public int Pid { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string? ExecutablePath { get; init; }
    public string? MainWindowTitle { get; init; }
    public bool IsCriticalSystemProcess { get; init; }
}

public sealed class ServiceInfo
{
    public string ServiceName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string BinaryPath { get; init; } = string.Empty;
    public uint CurrentState { get; init; }
    public uint StartType { get; init; }
    public bool IsCritical { get; init; }
    public bool IsRunning => CurrentState == 4; // SERVICE_RUNNING
}

public sealed class ScanItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string DisplayCategory { get; init; } = string.Empty;
    public ItemKind ItemKind { get; init; }
    public long SizeBytes { get; init; }
    public int FileCount { get; init; }
    public SafetyLevel SafetyLevel { get; init; }
    public string SafetySummary { get; init; } = string.Empty;
    public List<string> SafetyReasons { get; init; } = [];
    public List<string> AutoFixActions { get; init; } = [];
    public List<ProcessLockInfo> LockingProcesses { get; init; } = [];
    public List<ServiceInfo> RelatedServices { get; init; } = [];
    public bool IsAlreadyMoved { get; init; }
    public bool HasCloudPlaceholders { get; init; }
    public int InternalReparsePointCount { get; init; }
    public bool HasKernelDrivers { get; init; }
    public bool IsDirectory => ItemKind != ItemKind.LargeFile;
    public bool CanSelect => SafetyLevel != SafetyLevel.Blocked && !IsAlreadyMoved;

    public string SizeFormatted => FormatBytes(SizeBytes);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = CanSelect && value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int idx = 0;
        while (value >= 1024.0 && idx < units.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }
        return idx <= 1 ? $"{value:0} {units[idx]}" : $"{value:0.00} {units[idx]}";
    }
}
