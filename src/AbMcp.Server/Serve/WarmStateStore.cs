using System.Text;
using System.Text.Json;

namespace AbMcp.Server.Serve;

internal sealed class WarmStateData
{
    public List<string> RecentProcessors { get; set; } = [];
    public List<string> ConfiguredProcessors { get; set; } = [];
    public string? WarmName { get; set; }
}

/// <summary>
/// 持久化常驻服务的预热模板状态：记录最近使用的控制器型号与显式配置的预热型号列表。
/// </summary>
internal sealed class WarmStateStore
{
    public const string DefaultProcessor = "5069-L330ER";
    const int MaxRecent = 8;

    readonly object _gate = new();
    readonly string _path;
    WarmStateData _data;

    public WarmStateStore(string? statePath = null, IEnumerable<string>? cliConfigured = null)
    {
        _path = !string.IsNullOrWhiteSpace(statePath)
            ? statePath
            : Environment.GetEnvironmentVariable("ABMCP_WARM_STATE") is { Length: > 0 } env
                ? env
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "abmcp", "warm_state.json");
        _data = Load();
        if (cliConfigured is not null)
        {
            var list = Normalize(cliConfigured);
            if (list.Count > 0)
            {
                _data.ConfiguredProcessors = list;
                Save(_data);
            }
        }
    }

    public string StatePath => _path;

    public IReadOnlyList<string> RecentProcessors
    {
        get { lock (_gate) return _data.RecentProcessors.ToArray(); }
    }

    public IReadOnlyList<string> ConfiguredProcessors
    {
        get { lock (_gate) return _data.ConfiguredProcessors.ToArray(); }
    }

    public string? SavedWarmName
    {
        get { lock (_gate) return _data.WarmName; }
    }

    /// <summary>返回当前应预热的型号列表（最多 maxCount 个）：显式配置优先，其次最近使用，最后默认 5069-L330ER。</summary>
    public IReadOnlyList<string> GetTargetProcessors(int maxCount)
    {
        if (maxCount <= 0) return [];
        lock (_gate)
        {
            if (_data.ConfiguredProcessors.Count > 0)
                return _data.ConfiguredProcessors.Take(maxCount).ToArray();
            if (_data.RecentProcessors.Count > 0)
                return _data.RecentProcessors.Take(maxCount).ToArray();
            return [DefaultProcessor];
        }
    }

    public void RecordUsed(string? processorType)
    {
        if (string.IsNullOrWhiteSpace(processorType)) return;
        var norm = processorType.Trim();
        lock (_gate)
        {
            _data.RecentProcessors.RemoveAll(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
            _data.RecentProcessors.Insert(0, norm);
            if (_data.RecentProcessors.Count > MaxRecent)
                _data.RecentProcessors.RemoveRange(MaxRecent, _data.RecentProcessors.Count - MaxRecent);
            Save(_data);
        }
    }

    public void Configure(IEnumerable<string>? processors, string? warmName)
    {
        lock (_gate)
        {
            if (processors is not null)
                _data.ConfiguredProcessors = Normalize(processors);
            if (warmName is not null)
                _data.WarmName = warmName;
            Save(_data);
        }
    }

    static List<string> Normalize(IEnumerable<string> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in items)
        {
            var s = raw?.Trim();
            if (!string.IsNullOrEmpty(s) && seen.Add(s))
                list.Add(s);
        }
        return list;
    }

    WarmStateData Load()
    {
        try
        {
            if (!File.Exists(_path)) return new WarmStateData();
            var text = File.ReadAllText(_path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<WarmStateData>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return parsed ?? new WarmStateData();
        }
        catch
        {
            return new WarmStateData();
        }
    }

    void Save(WarmStateData data)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _path, true);
        }
        catch
        {
            // 状态文件写入失败不影响主流程
        }
    }
}
