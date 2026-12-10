using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AbMcp.Server.Tools;
using ModelContextProtocol.Protocol;

namespace AbMcp.Server.Serve;

internal sealed class ProjectSlots
{
    readonly int _capacity;
    string? _warmName;
    readonly WarmStateStore _warmState;

    public ProjectSlots(int capacity, string? warmName, IEnumerable<string>? configuredProcessors = null, string? warmStatePath = null)
    {
        _capacity = capacity;
        _warmState = new WarmStateStore(warmStatePath, configuredProcessors);
        _warmName = warmName ?? _warmState.SavedWarmName;
    }

    internal sealed class Peer(string id, string secret, Session session)
    {
        public string Id { get; } = id;
        public string Secret { get; } = secret;
        public Session Session { get; set; } = session;
        public Slot? Slot { get; set; }
    }

    internal sealed class Slot(Peer owner)
    {
        public Peer Owner { get; set; } = owner;
        public Session Project => Owner.Session;
        public string Invitation { get; } = Token();
        public DateTimeOffset LastActivity { get; set; }
    }

    sealed record WarmEntry(string Processor, string ControllerName, int Revision, Session Session, DateTimeOffset CreatedAt);
    sealed record SlotStatus(string Owner, string[] Members, string? Path, bool Dirty, DateTimeOffset LastActivity);
    readonly ConcurrentDictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    readonly List<Slot> _slots = [];
    readonly List<WarmEntry> _warms = [];
    readonly HashSet<string> _failedWarms = new(StringComparer.OrdinalIgnoreCase);
    readonly ToolCatalog _catalog = new();
    SlotStatus[] _snapshot = [];
    string[] _warmReadySnapshot = [];
    long _loadMs, _toolMs, _loadCount, _toolCount;
    public int PeerCount => _peers.Count;
    public bool HasOpenProjects => Volatile.Read(ref _snapshot).Length != 0;
    public bool NeedsWarm => _warmName is not null && NextWarmProcessor() is not null;

    static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    Session NewSession() => new()
    {
        RecordProjectLoad = RecordLoad,
        AcquireLocatorSlot = AcquireLocatorSlotAsync,
        PrepareAssemblyTemplate = PrepareAssemblyTemplateAsync,
    };

    public Peer Register()
    {
        string id = Guid.NewGuid().ToString("N");
        var peer = new Peer(id, Token(), NewSession());
        if (!_peers.TryAdd(id, peer)) throw new InvalidOperationException("会话 ID 冲突");
        return peer;
    }

    public Peer Authenticate(Request request)
    {
        if (request.SessionId is not null && request.Secret is { Length: 64 }
            && _peers.TryGetValue(request.SessionId, out var peer)
            && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(peer.Secret), System.Text.Encoding.UTF8.GetBytes(request.Secret)))
            return peer;
        throw new PipeError("invalid_session", "会话已关闭或凭据无效，请重新连接并打开工程。");
    }

    public void Expire(Peer peer) => _peers.TryRemove(peer.Id, out _);

    public async Task<object?> ReleaseAsync(Peer peer)
    {
        try
        {
            if (peer.Slot is { } shared && shared.Owner == peer
                && _peers.Values.FirstOrDefault(other => other.Slot == shared) is { } successor)
            {
                await successor.Session.DisposeAsync();
                successor.Session = peer.Session;
                shared.Owner = successor;
                peer.Slot = null;
                return null;
            }
            await peer.Session.DisposeAsync();
            return null;
        }
        finally
        {
            if (peer.Slot?.Owner == peer && peer.Session.Project is null) Remove(peer.Slot);
            peer.Slot = null;
            Publish();
        }
    }

    void RecordLoad(long ms)
    {
        Interlocked.Add(ref _loadMs, ms);
        Interlocked.Increment(ref _loadCount);
    }

    string? NextWarmProcessor()
    {
        if (_warmName is null) return null;
        if (_slots.Count + _warms.Count >= _capacity) return null;
        var targets = _warmState.GetTargetProcessors(_capacity);
        foreach (var proc in targets)
        {
            if (_warms.Any(w => w.Processor.Equals(proc, StringComparison.OrdinalIgnoreCase) && w.ControllerName == _warmName))
                continue;
            if (_failedWarms.Contains(proc))
                continue;
            return proc;
        }
        return null;
    }

    void PublishWarms() =>
        Volatile.Write(ref _warmReadySnapshot, _warms.Select(w => $"{w.Processor}@{w.ControllerName}").ToArray());

    public async Task<object?> WarmAsync(Func<bool>? hasPendingRequests = null)
    {
        if (_warmName is null || _slots.Count != 0) return null;
        if (hasPendingRequests?.Invoke() == true) return null;
        var proc = NextWarmProcessor();
        if (proc is null) return null;

        var warmName = _warmName;
        var session = NewSession();
        try
        {
            var safeTag = new string(proc.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            var path = session.NewWorkFile($"warm_{safeTag}", ".ACD");
            await session.CreateAsync(path, proc, warmName, 37);
            _warms.Add(new WarmEntry(proc, warmName, 37, session, DateTimeOffset.UtcNow));
            PublishWarms();
            ServeLog.Write($"template ready processor={proc} name={warmName}");
        }
        catch (Exception e)
        {
            _failedWarms.Add(proc);
            await session.DisposeAsync();
            ServeLog.Write($"template failed processor={proc} type={e.GetType().Name}");
        }
        return null;
    }

    async Task DropAllWarmsAsync()
    {
        while (_warms.Count > 0)
            await DropOldestWarmAsync();
        _failedWarms.Clear();
    }

    async Task DropOldestWarmAsync()
    {
        if (_warms.Count == 0) return;
        var oldest = _warms[0];
        _warms.RemoveAt(0);
        PublishWarms();
        try { await oldest.Session.DisposeAsync(); } catch { }
    }

    async Task EnsureRoomForSlotAsync(int needed = 1)
    {
        while (_slots.Count + _warms.Count + needed > _capacity && _warms.Count > 0)
            await DropOldestWarmAsync();
    }

    async Task<Session?> ClaimWarmTemplateAsync(string path, string processor, string controller, int revision)
    {
        var idx = _warms.FindIndex(w =>
            w.Revision == revision &&
            w.Processor.Equals(processor, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(w.ControllerName, controller, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return null;
        var entry = _warms[idx];
        _warms.RemoveAt(idx);
        PublishWarms();
        try
        {
            await entry.Session.ForkAsync(path);
            return entry.Session;
        }
        catch (Exception e)
        {
            ServeLog.Write($"template claim failed processor={processor} type={e.GetType().Name}");
            try { await entry.Session.DisposeAsync(); } catch { }
            return null;
        }
    }

    async Task<Session?> PrepareAssemblyTemplateAsync(string path, string processor, string controller, int revision, bool eligible)
    {
        var warm = eligible ? await ClaimWarmTemplateAsync(path, processor, controller, revision) : null;
        if (warm is null) await EnsureRoomForSlotAsync(1);
        return warm;
    }

    public async Task<object?> DisposeWarmAsync()
    {
        await DropAllWarmsAsync();
        return null;
    }

    async Task<bool> AcquireLocatorSlotAsync()
    {
        if (_slots.Count >= _capacity) return false;
        await EnsureRoomForSlotAsync(1);
        return true;
    }

    public CallToolResult Status(Peer peer, TimeSpan uptime, FifoExecutor queue)
    {
        var rows = Volatile.Read(ref _snapshot);
        var readyWarms = Volatile.Read(ref _warmReadySnapshot);
        return Result(nameof(ControlTools.ServerStatus), new
        {
            pid = Environment.ProcessId,
            uptimeMs = (long)uptime.TotalMilliseconds,
            queueLength = queue.Queued,
            running = queue.Running,
            connectedSessions = PeerCount,
            openSlots = rows.Length,
            capacity = _capacity,
            warmTemplateReady = readyWarms.Length > 0,
            warmName = _warmName,
            warmTemplates = readyWarms,
            warmTargets = _warmName is null ? Array.Empty<string>() : _warmState.GetTargetProcessors(_capacity),
            recentProcessors = _warmState.RecentProcessors,
            configuredProcessors = _warmState.ConfiguredProcessors,
            warmStatePath = _warmState.StatePath,
            slots = rows.Where(s => s.Members.Contains(peer.Id)).Select(s => new
            {
                path = s.Path, dirty = s.Dirty, lastActivity = s.LastActivity, owner = s.Owner == peer.Id,
            }),
            sdkProjectLoadMs = Interlocked.Read(ref _loadMs),
            sdkProjectLoads = Interlocked.Read(ref _loadCount),
            toolMs = Interlocked.Read(ref _toolMs),
            toolCalls = Interlocked.Read(ref _toolCount),
        });
    }

    /// <summary>没有工程的会话调 Bootstrap 不碰 SDK：不排队直接答，免得排在几分钟的预热加载后面。</summary>
    public bool AnswersWithoutQueue(Peer peer, Request request) =>
        request.Name == "Bootstrap" && peer.Slot is null && peer.Session.Project is null;

    public Task<CallToolResult> BootstrapWithoutQueueAsync(Peer peer) => peer.Session.Busy
        // 本会话正在冷开/冷建工程：别等会话锁，直接报状态
        ? Task.FromResult(Tool.Text(J.S(new { ok = true, tool = "Bootstrap", result = new
          {
              server = "abmcp " + Env.Version + " build " + Wire.BuildId, mode = Env.Mode, busy = true, project = (object?)null,
              next = "本会话正在建或开工程（冷执行约 330 s），完成后再调 Bootstrap，project 字段出现即可接着写；不要重调 CreateProject/OpenProject",
          } }), false))
        : _catalog.InvokeAsync(peer.Session, "Bootstrap", new());

    public async Task<object?> InvokeAsync(Peer peer, Request request)
    {
        // The lease can expire while a request waits for the SDK.
        Authenticate(request);
        string name = request.Name!;
        var args = request.Arguments ?? new();
        var sw = Stopwatch.StartNew();
        long openBefore = Interlocked.Read(ref _loadMs);
        string outcome = "error";
        try
        {
            var result = await DispatchAsync(peer, name, args);
            outcome = result.IsError == true ? "error" : "ok";
            return result;
        }
        finally
        {
            if (peer.Slot is { } current)
            {
                if (current.Project.Project is null) Remove(current);
                else current.LastActivity = DateTimeOffset.UtcNow;
            }
            else if (peer.Session.Project is not null)
            {
                var opened = new Slot(peer) { LastActivity = DateTimeOffset.UtcNow };
                _slots.Add(opened);
                peer.Slot = opened;
            }
            long elapsed = sw.ElapsedMilliseconds;
            long load = Interlocked.Read(ref _loadMs) - openBefore;
            Interlocked.Add(ref _toolMs, Math.Max(0, elapsed - load));
            Interlocked.Increment(ref _toolCount);
            Publish();
            ServeLog.Write($"tool={(_catalog.Contains(name) ? name : "unknown")} outcome={outcome} ms={elapsed} loadMs={load}");
        }
    }

    async Task<CallToolResult> DispatchAsync(Peer peer, string name, Dictionary<string, JsonElement> args)
    {
        var slot = peer.Slot;
        switch (name)
        {
            case nameof(ControlTools.ShareProject):
                NoExtras(args);
                return Result(name, new { invitation = Owned(peer).Invitation });
            case nameof(ControlTools.AttachProject):
                NoExtras(args, "invitation");
                if (slot is not null) throw new UserError("本会话已有工程槽，请先 CloseProject。");
                var key = RequiredString(args, "invitation");
                peer.Slot = _slots.FirstOrDefault(s => s.Invitation == key)
                    ?? throw new UserError("邀请无效或工程已经关闭。");
                return Result(name, new { attached = peer.Slot.Project.ProjectPath });
            case nameof(ControlTools.ResetProject):
                NoExtras(args, "path");
                var owned = Owned(peer);
                string newPath = FullPath(RequiredString(args, "path"));
                EnsureAvailable(newPath);
                var oldPath = owned.Project.ProjectPath;
                return Result(name, new { previousPath = oldPath, path = await owned.Project.ForkAsync(newPath) });
            case nameof(ControlTools.ConfigureWarmTemplates):
                NoExtras(args, "processors", "warmName", "clearUnused");
                List<string>? newProcs = null;
                if (args.TryGetValue("processors", out var procsEl) && procsEl.ValueKind != JsonValueKind.Null)
                {
                    if (procsEl.ValueKind != JsonValueKind.String) throw new UserError("processors 必须是 JSON 字符串数组");
                    newProcs = J.Parse<List<string>>(procsEl.GetString()!, "processors");
                }
                string? newWarmName = null;
                if (args.TryGetValue("warmName", out var wnEl) && wnEl.ValueKind != JsonValueKind.Null)
                {
                    if (wnEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(wnEl.GetString()))
                        throw new UserError("warmName 必须是非空字符串");
                    newWarmName = wnEl.GetString()!.Trim();
                    Ops.RequireName(newWarmName, "预热控制器名");
                    _warmName = newWarmName;
                }
                bool clearUnused = args.TryGetValue("clearUnused", out var cuEl) && cuEl.ValueKind == JsonValueKind.True;
                _warmState.Configure(newProcs, newWarmName);
                _failedWarms.Clear();
                if (clearUnused)
                {
                    var keepTargets = _warmState.GetTargetProcessors(_capacity).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    for (int i = _warms.Count - 1; i >= 0; i--)
                    {
                        if (!keepTargets.Contains(_warms[i].Processor) || !string.Equals(_warms[i].ControllerName, _warmName, StringComparison.OrdinalIgnoreCase))
                        {
                            var removed = _warms[i];
                            _warms.RemoveAt(i);
                            try { await removed.Session.DisposeAsync(); } catch { }
                        }
                    }
                    PublishWarms();
                }
                return Result(name, new
                {
                    warmName = _warmName,
                    warmTargets = _warmName is null ? Array.Empty<string>() : _warmState.GetTargetProcessors(_capacity),
                    configuredProcessors = _warmState.ConfiguredProcessors,
                    recentProcessors = _warmState.RecentProcessors,
                    readyTemplates = Volatile.Read(ref _warmReadySnapshot),
                    warmStatePath = _warmState.StatePath,
                });
            case nameof(ProjectTools.OpenProject):
                NoExtras(args, "path", "acdPath", "overwrite");
                string source = FullPath(RequiredString(args, "path"));
                bool imported = Path.GetExtension(source).ToLowerInvariant() is ".l5x" or ".l5k";
                string? output = imported ? OptionalPath(args, "acdPath") : null;
                if (args.TryGetValue("overwrite", out var overwrite) &&
                    overwrite.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new UserError("overwrite 必须是布尔值。");
                if (slot is not null && (SamePath(slot.Project.ProjectPath, source) || SamePath(slot.Project.SourcePath, source))
                    && (output is null || SamePath(slot.Project.ProjectPath, output)))
                {
                    var m = await slot.Project.ModelAsync();
                    return Result(name, new
                    {
                        r = new { opened = slot.Project.ProjectPath, from = source, reused = true, ms = 0 },
                        controller = m.ControllerName, processor = m.ProcessorType, revision = m.SoftwareRevision,
                        programs = m.Programs.Select(p => p.Name),
                    });
                }
                RequireVacancy(peer);
                EnsureAvailable(source);
                if (imported)
                    EnsureAvailable(output ?? Path.ChangeExtension(source, ".ACD"));
                await EnsureRoomForSlotAsync(1);
                SetPath(args, "path", source);
                if (output is not null) SetPath(args, "acdPath", output);
                var openRes = await _catalog.InvokeAsync(slot?.Project ?? peer.Session, name, args);
                if (openRes.IsError != true && peer.Session.Project is not null)
                {
                    try { _warmState.RecordUsed((await peer.Session.ModelAsync()).ProcessorType); } catch { }
                }
                return openRes;
            case nameof(ProjectTools.CreateProject):
                NoExtras(args, "path", "processorType", "name", "revision");
                string path = FullPath(RequiredString(args, "path"));
                string processor = RequiredString(args, "processorType");
                string controller = RequiredString(args, "name");
                int revision = 37;
                if (args.TryGetValue("revision", out var value) && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out revision)))
                    throw new UserError("revision 必须是整数。");
                try { Ops.RequireName(controller, "控制器名"); }
                catch (UserError e) { return Tool.Text(J.S(new { ok = false, tool = name, error = e.Message }), true); }
                RequireVacancy(peer);
                EnsureAvailable(path);
                _warmState.RecordUsed(processor);
                var sw = Stopwatch.StartNew();
                if (await ClaimWarmTemplateAsync(path, processor, controller, revision) is { } warm)
                {
                    await peer.Session.DisposeAsync();
                    peer.Session = warm;
                    return Result(name, new { created = path, processor, name = controller, revision, warm = true, ms = sw.ElapsedMilliseconds });
                }
                await EnsureRoomForSlotAsync(1);
                SetPath(args, "path", path);
                break;
            case nameof(ProjectTools.CloseProject) when slot is not null && slot.Owner != peer:
                NoExtras(args, "save", "discard");
                if (args.TryGetValue("save", out var save) && save.ValueKind != JsonValueKind.False)
                    throw new UserError("附加会话的 CloseProject 只解除附加。请单独调用 SaveProject 保存。");
                if (args.TryGetValue("discard", out var discard) && discard.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new UserError("discard 必须是布尔值。");
                peer.Slot = null;
                return Result(name, new { detached = true, saved = false });
            case nameof(ProjectTools.SaveProjectAs):
                NormalizeOutput(args, "path", slot);
                break;
            case nameof(ReadTools.ExportComponent):
            case nameof(EngineeringTools.ExportTagsCsv):
                NormalizeOutput(args, "outPath");
                break;
            case nameof(EngineeringTools.CompareProjects):
                string left = FullPath(RequiredString(args, "leftPath"));
                string right = FullPath(RequiredString(args, "rightPath"));
                bool leftNeedsSlot = NeedsCompareSlot(left, slot);
                bool rightNeedsSlot = NeedsCompareSlot(right, slot);
                if ((leftNeedsSlot || rightNeedsSlot) && !await AcquireLocatorSlotAsync()) Busy();
                SetPath(args, "leftPath", left);
                SetPath(args, "rightPath", right);
                break;
            case nameof(ProjectTools.ConvertProject):
                NormalizeOutput(args, "outPath");
                if (!await AcquireLocatorSlotAsync()) Busy();
                break;
            case nameof(ResidentAssembly.AssembleProgram):
                // Assembly may need its own Locator copy in addition to the build project.
                if (_capacity - _slots.Count < 2) Busy();
                await using (var assembly = new Session
                {
                    RecordProjectLoad = RecordLoad,
                    ValidateOutputPath = p => EnsureAvailable(p),
                    PrepareAssemblyTemplate = PrepareAssemblyTemplateAsync,
                })
                    return await _catalog.InvokeAsync(assembly, name, args);
        }
        return await _catalog.InvokeAsync(slot?.Project ?? peer.Session, name, args);
    }

    void RequireVacancy(Peer peer)
    {
        if (peer.Slot is not null) throw new UserError("本会话已有工程槽。切换工程前请 CloseProject。");
        if (_slots.Count >= _capacity) Busy();
    }

    static void Busy() => throw new PipeError("project_busy", "SDK 工程槽占用中。等待持有者关闭后重新发出请求，或用邀请显式 AttachProject。");

    static Slot Owned(Peer peer) => peer.Slot is { } slot && slot.Owner == peer
        ? slot : throw new UserError("该操作需要本会话拥有一个打开的工程槽。");

    void Remove(Slot slot)
    {
        _slots.Remove(slot);
        slot.Owner.Slot = null;
        foreach (var peer in _peers.Values)
            if (peer.Slot == slot) peer.Slot = null;
    }

    void Publish() => Volatile.Write(ref _snapshot, _slots.Select(s => new SlotStatus(s.Owner.Id,
        _peers.Values.Where(p => p.Slot == s).Select(p => p.Id).ToArray(),
        s.Project.ProjectPath, s.Project.Dirty, s.LastActivity)).ToArray());

    void NormalizeOutput(Dictionary<string, JsonElement> args, string key, Slot? except = null)
    {
        string path = FullPath(RequiredString(args, key));
        EnsureAvailable(path, except);
        SetPath(args, key, path);
    }

    void EnsureAvailable(string path, Slot? except = null)
    {
        if (_slots.Any(s => s != except && (SamePath(s.Project.ProjectPath, path)
            || SamePath(s.Project.SourcePath, path) || SamePath(s.Project.OpenedFrom, path))))
            throw new PipeError("project_busy", "该路径由其他工程槽占用。请等待工程关闭，或用邀请显式 AttachProject。");
    }

    bool NeedsCompareSlot(string path, Slot? slot)
    {
        if (SamePath(slot?.Project.ProjectPath, path)) return false;
        EnsureAvailable(path);
        return Path.GetExtension(path).Equals(".acd", StringComparison.OrdinalIgnoreCase);
    }

    static bool SamePath(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    static string FullPath(string path) => Path.IsPathFullyQualified(path)
        ? Path.GetFullPath(path) : throw new UserError("工程路径必须是绝对路径。");

    static string? OptionalPath(Dictionary<string, JsonElement> args, string key) =>
        args.TryGetValue(key, out var val) && val.ValueKind != JsonValueKind.Null ? FullPath(RequiredString(args, key)) : null;

    static void SetPath(Dictionary<string, JsonElement> args, string key, string path) =>
        args[key] = JsonSerializer.SerializeToElement(path);

    static string RequiredString(Dictionary<string, JsonElement> args, string key) =>
        args.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw new UserError($"缺少非空字符串参数：{key}");

    internal static void NoExtras(Dictionary<string, JsonElement> args, params string[] allowed)
    {
        if (args.Keys.Any(k => !allowed.Contains(k))) throw new UserError("工具参数含未知字段。");
    }

    static CallToolResult Result(string name, object value) => Tool.Text(J.S(new { ok = true, tool = name, result = value }), false);
}

internal sealed class PipeError(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    /// <summary>错误来自服务端的响应（请求已送达并被服务端拒绝），不是本地连不上。</summary>
    public bool FromServer { get; init; }
}
