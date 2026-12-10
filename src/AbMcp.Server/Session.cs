// 常驻会话：一个进程同时持有一个打开的 Logix 工程（SDK LogixProject），所有 SDK 调用串行执行。
// 读类工具用「整工程 L5X 快照」解析出的 ProjectModel；任何写操作都会让快照失效，下次读时重新导出。
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AbMcp.Analysis;
using RockwellAutomation.LogixDesigner;
using RockwellAutomation.LogixDesigner.Logging;

namespace AbMcp.Server;

/// <summary>收集 SDK 事件。每个操作开始前 Clear，结束后取走。</summary>
public sealed class EventCollector : OperationEvent
{
    readonly List<string> _lines = new();
    public void Clear() { lock (_lines) _lines.Clear(); }
    public string[] Take() { lock (_lines) { var a = _lines.ToArray(); _lines.Clear(); return a; } }
    public Action<string>? OnEvent { get; set; }
    void Add(string s) { lock (_lines) { if (_lines.Count < 5000) _lines.Add(s); } OnEvent?.Invoke(s); }
    protected override void LogStatusMessage(string projectFile, string message) => Add(message);
    protected override void LogErrorMessage(string projectFile, string message) => Add("ERROR " + message);
    protected override void SetProgress(string projectFile, int value) { }
}

/// <summary>本会话里通过 MCP 改过的位置，供编译失败时优先二分。</summary>
public sealed record ChangeRecord(DateTime At, string Kind, string? Program, string? Routine, string Detail);

public sealed class Session : IAsyncDisposable
{
    public LogixProject? Project { get; private set; }
    public string? ProjectPath { get; private set; }       // 当前工作 ACD
    public string? OpenedFrom { get; private set; }        // 当前 SDK 句柄打开的文件
    internal string? SourcePath { get; private set; }      // 用户打开或 ResetProject 切换到的路径
    public bool Dirty { get; private set; }
    public DateTime? OpenedAt { get; private set; }
    public string WorkDir { get; }
    public EventCollector Events { get; } = new();
    internal Action<long>? RecordProjectLoad { get; init; }
    internal Action<string>? ValidateOutputPath { get; init; }
    internal Func<Task<bool>>? AcquireLocatorSlot { get; init; }
    internal Func<string, string, string, int, bool, Task<Session?>>? PrepareAssemblyTemplate { get; init; }
    public List<ChangeRecord> Changes { get; } = new();
    readonly SemaphoreSlim _lock = new(1, 1);
    ProjectModel? _model;
    string? _modelFile;

    public Session()
    {
        var root = Environment.GetEnvironmentVariable("ABMCP_WORK");
        if (string.IsNullOrWhiteSpace(root)) root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "abmcp", "work");
        WorkDir = Path.Combine(root, $"{DateTime.Now:yyyyMMdd_HHmmss}_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(WorkDir);
    }

    public string Work(string name) => Path.Combine(WorkDir, name);
    public string NewWorkFile(string prefix, string ext = ".L5X") => Work($"{prefix}_{DateTime.Now:HHmmss_fff}_{Guid.NewGuid().ToString("N")[..6]}{ext}");

    public LogixProject RequireProject() =>
        Project ?? throw new UserError("没有打开的工程。先调用 OpenProject 或 CreateProject。");

    /// <summary>有 SDK 操作正在执行（如冷开/冷建工程）。</summary>
    public bool Busy => _lock.CurrentCount == 0;

    /// <summary>所有 SDK 操作走这里：串行、清事件、计时。</summary>
    public async Task<T> Run<T>(Func<LogixProject?, Task<T>> body)
    {
        await _lock.WaitAsync();
        try { Events.Clear(); return await body(Project); }
        finally { _lock.Release(); }
    }

    public void MarkChanged(string kind, string? program, string? routine, string detail)
    {
        Dirty = true; _model = null;
        Changes.Add(new ChangeRecord(DateTime.Now, kind, program, routine, detail));
    }

    public void InvalidateModel() => _model = null;

    // ---------- 生命周期 ----------
    public async Task<object> OpenAsync(string path, string? acdPath, bool overwrite)
    {
        if (!File.Exists(path)) throw new UserError($"文件不存在：{path}");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".acd" or ".l5x" or ".l5k")) throw new UserError("只支持 .ACD、.L5X 或 .L5K");
        if (Project is not null) throw new UserError($"已经打开了 {ProjectPath}。先 CloseProject（需要的话先 SaveProject）。");
        var sw = Stopwatch.StartNew();
        bool imported = ext is ".l5x" or ".l5k";
        string work = imported ? acdPath ?? Path.ChangeExtension(path, ".ACD") : path;
        if (imported && !Path.GetExtension(work).Equals(".acd", StringComparison.OrdinalIgnoreCase))
            throw new UserError("acdPath 必须指向 .ACD 文件。");
        if (imported && File.Exists(work) && !overwrite)
            throw new UserError($"目标 ACD 已存在：{work}。换 acdPath 或传 overwrite=true。");
        LogixProject? p = null;
        try
        {
            p = await LogixProject.OpenLogixProjectAsync(path, Events);
            if (imported) await p.SaveAsAsync(work, overwrite);
        }
        catch
        {
            p?.Dispose();
            throw;
        }
        finally { RecordProjectLoad?.Invoke(sw.ElapsedMilliseconds); }
        Project = p; ProjectPath = work; OpenedFrom = SourcePath = path; OpenedAt = DateTime.Now; Dirty = false; _model = null; Changes.Clear();
        return new { opened = work, from = path, ms = sw.ElapsedMilliseconds };
    }

    public async Task<object> CreateAsync(string path, string processor, string name, int revision)
    {
        if (Project is not null) throw new UserError($"已经打开了 {ProjectPath}。先 CloseProject。");
        if (File.Exists(path)) throw new UserError($"文件已存在：{path}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sw = Stopwatch.StartNew();
        LogixProject p;
        try { p = await LogixProject.CreateNewProjectAsync(path, (uint)revision, processor, name, new OperationEvent[] { Events }); }
        finally { RecordProjectLoad?.Invoke(sw.ElapsedMilliseconds); }
        Project = p; ProjectPath = path; OpenedFrom = SourcePath = path; OpenedAt = DateTime.Now; Dirty = false; _model = null; Changes.Clear();
        return new { created = path, processor, name, revision, ms = sw.ElapsedMilliseconds };
    }

    public async Task SaveAsync()
    {
        var project = RequireProject();
        if (ProjectPath is { } work && !string.Equals(work, OpenedFrom, StringComparison.OrdinalIgnoreCase))
            await project.SaveAsAsync(work, true);
        else await project.SaveAsync();
        Dirty = false;
    }

    internal async Task<string> ForkAsync(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".acd", StringComparison.OrdinalIgnoreCase) || File.Exists(path))
            throw new UserError("ResetProject 需要一个尚不存在的 .ACD 路径。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await RequireProject().SaveAsAsync(path, false);
        // SaveAs 生成副本，SDK 句柄仍绑定到 OpenedFrom。
        ProjectPath = SourcePath = path;
        Dirty = false;
        Changes.Clear();
        return path;
    }

    public async Task CloseAsync()
    {
        try { Project?.Dispose(); }
        finally
        {
            Project = null; ProjectPath = null; OpenedFrom = SourcePath = null; OpenedAt = null;
            _model = null; Dirty = false; Changes.Clear();
        }
        await Task.CompletedTask;
    }

    /// <summary>把当前工程导出成整工程 L5X（不改变工作路径，实测 SaveAs(L5X) 后 Save 仍写 ACD）。</summary>
    public async Task<string> ExportFullAsync(string? target = null)
    {
        var p = RequireProject();
        var file = target ?? NewWorkFile("full");
        await p.SaveAsAsync(file, true);
        return file;
    }

    /// <summary>重载整工程 L5X。失败时恢复工作 ACD 和重载前的内存状态。</summary>
    public async Task ReloadFromL5xAsync(string l5xPath)
    {
        var work = ProjectPath ?? throw new UserError("没有打开的工程");
        var current = RequireProject();
        bool wasDirty = Dirty;
        var diskBackup = File.Exists(work) ? NewWorkFile("reload_disk", ".ACD") : null;
        if (diskBackup is not null) File.Copy(work, diskBackup);
        var snapshot = wasDirty || diskBackup is null ? NewWorkFile("reload_bak", ".ACD") : null;
        if (snapshot is not null) await current.SaveAsAsync(snapshot, false);

        current.Dispose();
        Project = null;
        _model = null;
        LogixProject? p = null;
        bool saving = false;
        try
        {
            p = await OpenReloadHandleAsync(l5xPath);
            saving = true;
            await p.SaveAsAsync(work, true);
        }
        catch (Exception reloadError)
        {
            try
            {
                p?.Dispose();
                if (saving && diskBackup is not null) File.Copy(diskBackup, work, true);
                string recoveryPath = snapshot ?? work;
                Project = await OpenReloadHandleAsync(recoveryPath);
                OpenedFrom = recoveryPath;
                Dirty = wasDirty;
            }
            catch (Exception recoveryError)
            {
                throw new InvalidOperationException(
                    $"重载失败：{reloadError.Message}。恢复失败：{recoveryError.Message}。"
                    + $"工作 ACD：{work}。磁盘备份：{diskBackup}。内存快照：{snapshot}。",
                    new AggregateException(reloadError, recoveryError));
            }
            throw;
        }
        Project = p;
        OpenedFrom = l5xPath;
        Dirty = false;
    }

    async Task<LogixProject> OpenReloadHandleAsync(string path)
    {
        var sw = Stopwatch.StartNew();
        try { return await LogixProject.OpenLogixProjectAsync(path, Events); }
        finally { RecordProjectLoad?.Invoke(sw.ElapsedMilliseconds); }
    }

    /// <summary>取读模型；没有缓存就导出一次。调用方需已持有锁（在 Run 里调用）。</summary>
    public async Task<ProjectModel> ModelAsync()
    {
        if (_model is not null) return _model;
        var file = await ExportFullAsync();
        _model = ProjectModel.Load(file);
        if (_modelFile is not null && _modelFile != file) TryDelete(_modelFile);
        _modelFile = file;
        return _model;
    }

    public string? ModelFile => _modelFile;

    static void TryDelete(string f) { try { File.Delete(f); } catch { } }

    public async ValueTask DisposeAsync() => await CloseAsync();
}

/// <summary>调用方用错了（参数、状态），信息原样回给 AI。</summary>
public sealed class UserError(string message) : Exception(message);

/// <summary>解析 SDK 导入日志（ImportLog XML，经事件逐行送来）。</summary>
public static class ImportLog
{
    public sealed record Entry(string Severity, string Mnemonic, string? Secondary, string Message, string? Target, int? Line, int? Column, int? Rung);

    public static List<Entry> Parse(IEnumerable<string> events)
    {
        var sb = new StringBuilder();
        foreach (var e in events)
            if (e.StartsWith("ImportLog ")) sb.AppendLine(e["ImportLog ".Length..]);
        var text = sb.ToString();
        var list = new List<Entry>();
        if (text.Length == 0) return list;
        foreach (Match m in Regex.Matches(text, @"<Exception\b(?<attrs>[^>]*)>(?<body>.*?)</Exception>", RegexOptions.Singleline))
        {
            string? Attr(string n) { var a = Regex.Match(m.Groups["attrs"].Value, n + @"\s*=\s*['""](?<v>[^'""]*)['""]"); return a.Success ? a.Groups["v"].Value : null; }
            var body = m.Groups["body"].Value;
            var msg = Regex.Match(body, @"<!\[CDATA\[(?<t>.*?)\]\]>", RegexOptions.Singleline);
            var tgt = Regex.Match(body, @"<Target>\s*(?<t>.*?)\s*</Target>", RegexOptions.Singleline);
            var target = tgt.Success ? System.Net.WebUtility.HtmlDecode(tgt.Groups["t"].Value) : null;
            int? rung = null;
            if (target is not null) { var r = Regex.Match(target, @"Rung\[@Number=""(?<n>\d+)""\]"); if (r.Success) rung = int.Parse(r.Groups["n"].Value); }
            list.Add(new Entry(Attr("Severity") ?? "", Attr("Mnemonic") ?? "", Attr("SecondaryMnemonic"),
                msg.Success ? msg.Groups["t"].Value.Trim() : body.Trim(), target,
                int.TryParse(Attr("Line"), out var l) ? l : null, int.TryParse(Attr("Column"), out var c) ? c : null, rung));
        }
        return list;
    }
}
