using System.Text.Json;
using HeartRate.Models;

namespace HeartRate.Services;

/// <summary>
/// 心率统计记录的本地持久化：JSON 文件位于 %LOCALAPPDATA%\HeartRate\records.json。
/// 记录按创建时间倒序保存（新的在前），支持增删改与防抖写盘。
/// </summary>
public static class HeartRateRecordStore
{
    private static readonly object _sync = new();
    private static readonly System.Threading.Timer _debounceTimer =
        new(_ => WriteToDisk(), null, Timeout.Infinite, Timeout.Infinite);

    private static List<HeartRateRecord>? _records;
    private static bool _dirty;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = false,
    };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HeartRate", "records.json");

    /// <summary>全部记录（新的在前）。首次访问时从磁盘加载。</summary>
    public static IReadOnlyList<HeartRateRecord> Records
    {
        get { EnsureLoaded(); return _records!; }
    }

    /// <summary>新增或覆盖一条记录（按 Id 匹配），并排回列表首位。</summary>
    public static void AddOrUpdate(HeartRateRecord record)
    {
        EnsureLoaded();
        lock (_sync)
        {
            _records!.RemoveAll(r => r.Id == record.Id);
            _records.Insert(0, record);
            _dirty = true;
        }
        _debounceTimer.Change(300, Timeout.Infinite);
    }

    public static void Remove(Guid id)
    {
        EnsureLoaded();
        lock (_sync)
        {
            if (_records!.RemoveAll(r => r.Id == id) > 0) _dirty = true;
        }
        _debounceTimer.Change(300, Timeout.Infinite);
    }

    public static HeartRateRecord? Find(Guid id)
    {
        EnsureLoaded();
        lock (_sync) return _records!.FirstOrDefault(r => r.Id == id);
    }

    /// <summary>立即落盘（退出前 / 停止记录等关键时机）。</summary>
    public static void SaveNow() => WriteToDisk();

    private static void EnsureLoaded()
    {
        if (_records is not null) return;
        lock (_sync)
        {
            if (_records is not null) return;
            var list = new List<HeartRateRecord>();
            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonSerializer.Deserialize<List<HeartRateRecord>>(
                        File.ReadAllText(FilePath), _jsonOptions);
                    if (loaded is not null) list = loaded;
                }
            }
            catch
            {
                // 记录文件损坏时按空列表启动，不阻塞应用
            }
            // 统一按创建时间倒序
            list.Sort((a, b) => b.StartTime.CompareTo(a.StartTime));
            _records = list;
        }
    }

    private static void WriteToDisk()
    {
        try
        {
            string json;
            lock (_sync)
            {
                if (!_dirty || _records is null) return;
                json = JsonSerializer.Serialize(_records, _jsonOptions);
                _dirty = false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, json);
        }
        catch
        {
            // 记录写盘失败不阻塞应用
        }
    }
}
