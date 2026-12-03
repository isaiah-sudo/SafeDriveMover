using System.Text.Json;
using System.Text.Json.Serialization;
using SafeDriveMover.Core.Models;

namespace SafeDriveMover.Core.Services;

public sealed class TransactionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();

    public string DataDirectory { get; }
    public string MovedItemsPath { get; }
    public string JournalPath { get; }
    public string LogsDirectory { get; }

    public event Action<string>? LogWritten;

    public TransactionStore(string? customDataDirectory = null)
    {
        DataDirectory = customDataDirectory ?? ResolveDefaultDataDirectory();
        Directory.CreateDirectory(DataDirectory);
        MovedItemsPath = Path.Combine(DataDirectory, "moved_items.json");
        JournalPath = Path.Combine(DataDirectory, "journal.json");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        Directory.CreateDirectory(LogsDirectory);
    }

    private static string ResolveDefaultDataDirectory()
    {
        string progData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SafeDriveMover");
        try
        {
            Directory.CreateDirectory(progData);
            string probe = Path.Combine(progData, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return progData;
        }
        catch
        {
            string local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SafeDriveMover");
            Directory.CreateDirectory(local);
            return local;
        }
    }

    public List<MoveRecord> LoadMovedItems()
    {
        lock (_gate)
        {
            return LoadJsonList<MoveRecord>(MovedItemsPath);
        }
    }

    public void SaveMovedItems(List<MoveRecord> items)
    {
        lock (_gate)
        {
            SaveJsonAtomic(MovedItemsPath, items);
        }
    }

    public void UpsertMovedItem(MoveRecord record)
    {
        lock (_gate)
        {
            var items = LoadJsonList<MoveRecord>(MovedItemsPath);
            int idx = items.FindIndex(r => r.Id == record.Id ||
                r.SourcePath.Equals(record.SourcePath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) items[idx] = record;
            else items.Add(record);
            SaveJsonAtomic(MovedItemsPath, items);
        }
    }

    public void RemoveMovedItem(string id)
    {
        lock (_gate)
        {
            var items = LoadJsonList<MoveRecord>(MovedItemsPath);
            items.RemoveAll(r => r.Id == id);
            SaveJsonAtomic(MovedItemsPath, items);
        }
    }

    public List<MoveTransaction> LoadJournal()
    {
        lock (_gate)
        {
            return LoadJsonList<MoveTransaction>(JournalPath);
        }
    }

    public void UpsertTransaction(MoveTransaction tx)
    {
        tx.UpdatedAtUtc = DateTime.UtcNow;
        lock (_gate)
        {
            var list = LoadJsonList<MoveTransaction>(JournalPath);
            int idx = list.FindIndex(t => t.Id == tx.Id);
            if (idx >= 0) list[idx] = tx;
            else list.Add(tx);
            SaveJsonAtomic(JournalPath, list);
        }
    }

    public void Log(string message)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        lock (_gate)
        {
            try
            {
                string logFile = Path.Combine(LogsDirectory, $"safedrivemover-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(logFile, line + Environment.NewLine);
            }
            catch { }
        }
        LogWritten?.Invoke(line);
    }

    private static List<T> LoadJsonList<T>(string path)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveJsonAtomic<T>(string path, List<T> data)
    {
        string tmp = path + ".tmp";
        string json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }
}
