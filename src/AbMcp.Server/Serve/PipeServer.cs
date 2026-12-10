using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;

namespace AbMcp.Server.Serve;

internal sealed class PipeServer(int slots, TimeSpan idle, string? warmName, IReadOnlyList<string>? warmProcessors = null, int warmIdleSec = 60)
{
    readonly string _epoch = Guid.NewGuid().ToString("N");
    readonly Stopwatch _uptime = Stopwatch.StartNew();
    readonly ProjectSlots _projects = new(slots, warmName, warmProcessors);
    readonly FifoExecutor _queue = new();
    readonly ConcurrentDictionary<int, Task> _connections = new();
    int _connectionId;
    volatile bool _retiring;
    int _activeCalls; // 正在处理的工具调用（不含只挂着的 lease 连接）
    readonly object _admit = new(); // 调用准入和退役决定在同一把锁里，决定退役后不再接新调用
    bool _closing;
    long _lastActivity;

    public static int Run(string[] args)
    {
        try
        {
            double hours = 8;
            const int capacity = 2; // The V37 A/B open, import and Build probe validated two live handles.
            string? warm = Environment.GetEnvironmentVariable("ABMCP_WARM_NAME") ?? "AbMcp_Template";
            int warmIdleSec = int.TryParse(Environment.GetEnvironmentVariable("ABMCP_WARM_IDLE_SEC"), out var wi) && wi >= 1 ? wi : 60;
            List<string>? warmProcs = Environment.GetEnvironmentVariable("ABMCP_WARM_PROCESSORS") is { Length: > 0 } envProcs
                ? envProcs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : null;
            foreach (string arg in args)
            {
                if (arg.StartsWith("--idle-hours=") && double.TryParse(arg[13..], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var parsed) && parsed is > 0 and <= 8760) hours = parsed;
                else if (arg.StartsWith("--warm-name=", StringComparison.Ordinal)) warm = arg[12..];
                else if (arg.StartsWith("--warm-processors=", StringComparison.Ordinal))
                    warmProcs = arg[18..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                else if (arg.StartsWith("--warm-idle-sec=", StringComparison.Ordinal) && int.TryParse(arg[16..], out var sec) && sec >= 1)
                    warmIdleSec = sec;
                else if (arg == "--no-warm") warm = null;
                else throw new UserError($"serve 参数无效：{arg}。可用 --idle-hours=<小时>、--warm-name=<名称>、--warm-processors=<型号列表>、--warm-idle-sec=<秒>、--no-warm。");
            }
            if (warm is not null) Ops.RequireName(warm, "预热控制器名");
            // Ownership is acquired and released on the same synchronous thread.
            var customPipe = Environment.GetEnvironmentVariable("ABMCP_PIPE");
            var mutexName = string.IsNullOrWhiteSpace(customPipe)
                ? @"Global\abmcp-sdk3-exclusive"
                : @"Global\abmcp-sdk-exclusive-" + customPipe;
            using var mutex = new Mutex(false, mutexName);
            static bool Take(Mutex m) { try { return m.WaitOne(0); } catch (AbandonedMutexException) { return true; } }
            if (!Take(mutex))
            {
                ServeLog.Write("start rejected: a service already owns this machine SDK instance");
                return 3;
            }
            // 旧代服务还在（旧会话在用旧版）：照常启动，不挡用户；Bootstrap 的 mode 里提示多代同时用 SDK
            if (string.IsNullOrWhiteSpace(customPipe) && Wire.OlderMutexes.Any(n => Mutex.TryOpenExisting(n, out var m) && Dispose(m)))
            {
                ServeLog.Write("an older-generation abmcp serve is also running");
                Env.Mode += "；注意：本机还有旧版 abmcp 常驻服务在用 SDK（旧会话），偶发 DCOM/COM 并发错误时重试即可，旧会话退出后自动消失";
            }
            static bool Dispose(Mutex m) { m.Dispose(); return true; }
            try { new PipeServer(capacity, TimeSpan.FromHours(hours), warm, warmProcs, warmIdleSec).RunAsync().GetAwaiter().GetResult(); }
            finally { mutex.ReleaseMutex(); }
            return 0;
        }
        catch (Exception e)
        {
            ServeLog.Write($"server failed type={e.GetType().Name}");
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    async Task RunAsync()
    {
        using var shutdown = new CancellationTokenSource();
        await using var queue = _queue;
        void Cancel(object? _, ConsoleCancelEventArgs e) { e.Cancel = true; shutdown.Cancel(); }
        Console.CancelKeyPress += Cancel;
        Task idleLoop = IdleAsync(shutdown);
        ServeLog.Write($"started slots={slots} idleSeconds={idle.TotalSeconds:F1}");
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                var pipe = Wire.Listen();
                try { await pipe.WaitForConnectionAsync(shutdown.Token); }
                catch { await pipe.DisposeAsync(); throw; }
                Touch();
                var id = Interlocked.Increment(ref _connectionId);
                if (_connections.Count >= 120)
                {
                    await pipe.DisposeAsync();
                    ServeLog.Write("connection limit reached");
                    continue;
                }
                Task connection = HandleAsync(pipe, shutdown.Token);
                _connections.TryAdd(id, connection);
                _ = RemoveWhenDoneAsync(id, connection);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            shutdown.Cancel();
            await Task.WhenAll(_connections.Values);
            await idleLoop;
            await _queue.DrainAsync(_projects.DisposeWarmAsync);
            ServeLog.Write("stopped");
        }
    }

    async Task RemoveWhenDoneAsync(int id, Task connection)
    {
        try { await connection; }
        finally { _connections.TryRemove(id, out _); Touch(); }
    }

    void Touch() => Interlocked.Exchange(ref _lastActivity, _uptime.ElapsedMilliseconds);

    async Task IdleAsync(CancellationTokenSource shutdown)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(shutdown.Token))
            {
                long quiet = _uptime.ElapsedMilliseconds - Interlocked.Read(ref _lastActivity);
                bool retireNow = false;
                if (_retiring)
                    lock (_admit)
                    {
                        // 先看调用和队列，再看工程槽：开工程的调用在发布工程槽之后才算结束，这个顺序不会漏掉刚开的工程
                        retireNow = Volatile.Read(ref _activeCalls) == 0 && !_queue.Running && _queue.Queued == 0 && !_projects.HasOpenProjects;
                        if (retireNow) _closing = true;
                    }
                bool sdkIdle = !_projects.HasOpenProjects && !_queue.Running && _queue.Queued == 0;
                // 退役：没有打开的工程、没有在跑的调用就退（挂着的 lease 不挡，前端会重连到新服务）
                if (_retiring ? retireNow
                    : _connections.IsEmpty && _projects.PeerCount == 0 && sdkIdle && quiet >= idle.TotalMilliseconds)
                {
                    ServeLog.Write(_retiring ? "retired exit" : "idle exit");
                    shutdown.Cancel();
                }
                else if (!_retiring && _projects.NeedsWarm && !_projects.HasOpenProjects && !_queue.Running && _queue.Queued == 0 && quiet >= warmIdleSec * 1000L)
                {
                    await _queue.Enqueue(() => _projects.WarmAsync(() => _queue.Queued > 0), shutdown.Token);
                    Touch();
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }

    async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using var connection = pipe;
        Request? request = null;
        try
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(stop);
            read.CancelAfter(TimeSpan.FromSeconds(10));
            request = await Wire.ReadAsync<Request>(pipe, read.Token);
            Validate(request);
            if (request.Op == "hello")
            {
                await WriteAsync(pipe, Response.Success(request.Id, new { build = Wire.BuildId, builtUtc = Wire.BuiltUtc, version = Env.Version, retiring = _retiring }), stop);
                return;
            }
            if (request.Op == "retire")
            {
                _retiring = true;
                ServeLog.Write("retire requested by newer front-end");
                await WriteAsync(pipe, Response.Success(request.Id, new { retiring = true }), stop);
                return;
            }
            if (request.Op == "lease")
            {
                await LeaseAsync(pipe, request, stop);
                return;
            }
            if (request.Epoch != _epoch)
                throw new PipeError("server_restarted", PipeClient.ReopenMessage);
            var peer = _projects.Authenticate(request);
            if (request.Name == nameof(ControlTools.ServerStatus))
            {
                ProjectSlots.NoExtras(request.Arguments ?? []);
                await WriteAsync(pipe, Response.Success(request.Id, _projects.Status(peer, _uptime.Elapsed, _queue)), stop);
                return;
            }
            lock (_admit)
            {
                // 已决定退役：请求没执行，前端会换到新服务重发
                if (_closing) throw new PipeError("server_restarted", PipeClient.ReopenMessage);
                Interlocked.Increment(ref _activeCalls);
            }
            try
            {
                if (_projects.AnswersWithoutQueue(peer, request))
                    await WriteAsync(pipe, Response.Success(request.Id, await _projects.BootstrapWithoutQueueAsync(peer)), stop);
                else
                    await ToolAsync(pipe, request, peer, stop);
            }
            finally { Interlocked.Decrement(ref _activeCalls); }
        }
        catch (Exception e) when (e is PipeError or UserError or JsonException or ArgumentException or FrameTooLargeException)
        {
            string code = e is PipeError error ? error.Code :
                e is FrameTooLargeException ? "response_too_large" : "invalid_request";
            string message = e is JsonException ? "JSON 请求格式或参数类型无效。" : e.Message;
            await TryWriteAsync(pipe, Response.Fail(request?.Id ?? "", code, message), stop);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            ServeLog.Write($"pipe ended type={e.GetType().Name}");
        }
        catch (Exception e)
        {
            ServeLog.Write($"request failed type={e.GetType().Name}");
            await TryWriteAsync(pipe, Response.Fail(request?.Id ?? "", "internal_error", $"服务处理请求失败：{e.GetType().Name}"), stop);
        }
    }

    static void Validate(Request request)
    {
        if (request.Version != Wire.Version) throw new PipeError("version_mismatch", "客户端与服务协议版本不一致。");
        if (request.Id is not { Length: > 0 and <= 80 } || request.Op is not ("lease" or "call" or "hello" or "retire"))
            throw new PipeError("invalid_request", "请求缺少有效的 id 或 op。");
        if (request.Op == "call" &&
            (request.Name is not { Length: > 0 and <= 100 } || request.TimeoutMs is < 1 or > 3_600_000))
            throw new PipeError("invalid_request", "工具名或 timeoutMs 无效。");
    }

    async Task LeaseAsync(Stream pipe, Request request, CancellationToken stop)
    {
        var peer = _projects.Register();
        try
        {
            await WriteAsync(pipe, Response.Success(request.Id,
                new { epoch = _epoch, sessionId = peer.Id, secret = peer.Secret }), stop);
            // EOF is the lease release. No payloads are valid on this connection.
            await pipe.ReadAsync(new byte[1], stop);
        }
        finally
        {
            _projects.Expire(peer);
            await _queue.DrainAsync(() => _projects.ReleaseAsync(peer));
        }
    }

    async Task ToolAsync(Stream pipe, Request request, ProjectSlots.Peer peer, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(request.TimeoutMs);
        var requestToken = timeout.Token;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var disconnect = pipe.ReadAsync(new byte[1], watch.Token).AsTask();
        int started = 0;
        var work = _queue.Enqueue(() =>
        {
            Volatile.Write(ref started, 1);
            requestToken.ThrowIfCancellationRequested();
            return _projects.InvokeAsync(peer, request);
        }, requestToken);
        var reply = work.WaitAsync(requestToken);
        try
        {
            if (await Task.WhenAny(reply, disconnect) == disconnect)
            {
                timeout.Cancel();
                _ = ObserveAsync(work);
                _ = ObserveAsync(reply);
                return;
            }
            var result = await reply;
            await WriteAsync(pipe, Response.Success(request.Id, result), stop);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _ = ObserveAsync(work);
            ServeLog.Write("tool deadline expired");
            var message = Volatile.Read(ref started) == 0
                ? "请求在排队时超时，已取消。"
                : "请求超时，调用已进入服务端执行，仍可能完成。请先读回状态再决定是否重试。";
            await TryWriteAsync(pipe, Response.Fail(request.Id, "request_timeout", message), stop);
        }
        finally
        {
            await watch.CancelAsync();
            await ObserveAsync(disconnect);
        }
    }

    static async Task ObserveAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception e) { ServeLog.Write($"detached operation ended type={e.GetType().Name}"); }
    }

    static async Task WriteAsync(Stream pipe, Response response, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await Wire.WriteAsync(pipe, response, timeout.Token);
    }

    static async Task TryWriteAsync(Stream pipe, Response response, CancellationToken stop)
    {
        try { await WriteAsync(pipe, response, stop); }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        { ServeLog.Write($"reply undelivered type={e.GetType().Name}"); }
    }
}
