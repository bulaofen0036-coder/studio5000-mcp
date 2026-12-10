using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace AbMcp.Server.Serve;

internal sealed class PipeClient : IAsyncDisposable
{
    internal const string ReopenMessage = "服务已重启或连接已中断，原会话工程需重新打开。请求未自动重放，请先确认工程状态。";
    sealed record Lease(string Epoch, string SessionId, string Secret);
    sealed record Connection(NamedPipeClientStream Pipe, Lease Lease);
    readonly SemaphoreSlim _connect = new(1, 1);
    Connection? _connection;

    static NamedPipeClientStream NewPipe() => new(".", Wire.PipeName, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    public async Task StartAsync(CancellationToken ct) => _ = await GetConnectionAsync(ct);

    /// <summary>常驻服务和本前端不是同一构建且没能替换时的提示（Bootstrap 附带给客户端）。</summary>
    public string? Warning { get; private set; }

    /// <summary>alive=false：没有服务在听；build=null：旧版服务（不认 hello）或 3 s 内没回话。</summary>
    static async Task<(bool Alive, string? Build, string BuiltUtc, bool Retiring)> HelloAsync(string op, CancellationToken ct)
    {
        await using var pipe = NewPipe();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { await pipe.ConnectAsync(250, ct); }
        catch (TimeoutException) { return (false, null, "", false); }
        try
        {
            var id = Guid.NewGuid().ToString("N");
            await Wire.WriteAsync(pipe, new Request(id, op), deadline.Token);
            var r = await Wire.ReadAsync<Response>(pipe, deadline.Token);
            if (!r.Ok || r.Result is not { } res) return (true, null, "", false);
            return (true, res.TryGetProperty("build", out var b) ? b.GetString() : null,
                res.TryGetProperty("builtUtc", out var u) ? u.GetString() ?? "" : "",
                res.TryGetProperty("retiring", out var t) && t.ValueKind == JsonValueKind.True);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (true, null, "", false); }
    }

    /// <summary>当前租用的服务正在退役：它退出后下一次调用自动重连到新服务（退役服务只在没有打开的工程时退出，不丢东西）。</summary>
    volatile bool _serviceRetiring;

    /// <summary>服务是别的构建时请它退役，等它空闲退出（最多 20 s）后由本版重新拉起；退不了就照用旧服务并给出提示。</summary>
    async Task EnsureSameBuildAsync(CancellationToken ct)
    {
        try
        {
            var (alive, build, builtUtc, retiring) = await HelloAsync("hello", ct);
            _serviceRetiring = false;
            if (!alive || build == Wire.BuildId) { Warning = null; return; }
            // 服务比本前端新（或一样新）：直接用它，旧前端不许让新服务退役
            if (build is not null && string.CompareOrdinal(builtUtc, Wire.BuiltUtc) >= 0 && builtUtc.Length > 0) { Warning = null; return; }
            if (build is not null)
            {
                if (!retiring) await HelloAsync("retire", ct);
                _serviceRetiring = true;
                for (int i = 0; i < 40; i++)
                {
                    await Task.Delay(500, ct);
                    if (!(await HelloAsync("hello", ct)).Alive) { Warning = null; _serviceRetiring = false; return; }
                }
            }
            Warning = build is null
                ? $"常驻服务是旧版（不支持自动替换，本前端 {Wire.BuildId}）：新版功能可能不可用；它空闲退出后会换成新版。"
                : $"常驻服务是较旧的构建 {build}（本前端 {Wire.BuildId}），已请它退役：它上面还有打开的工程或在跑的调用，处理完就退出，之后自动换成新版；在那之前新版功能可能不可用。";
        }
        catch (Exception e) when (e is IOException or JsonException or TimeoutException) { }
    }

    async Task<Connection> GetConnectionAsync(CancellationToken ct)
    {
        await _connect.WaitAsync(ct);
        try
        {
            if (_connection is not null) return _connection;
            await EnsureSameBuildAsync(ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var pipe = NewPipe();
            try
            {
                try { await pipe.ConnectAsync(250, deadline.Token); }
                catch (TimeoutException)
                {
                    await pipe.DisposeAsync();
                    Launch();
                    pipe = NewPipe();
                    await pipe.ConnectAsync(deadline.Token);
                }
                var id = Guid.NewGuid().ToString("N");
                await Wire.WriteAsync(pipe, new Request(id, "lease"), deadline.Token);
                var response = await Wire.ReadAsync<Response>(pipe, deadline.Token);
                Check(response, id);
                var lease = response.Result?.Deserialize<Lease>(Wire.Input)
                    ?? throw new IOException("服务未返回会话凭据。");
                return _connection = new Connection(pipe, lease);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await pipe.DisposeAsync();
                throw new PipeError("service_unavailable", $"15 秒内未能连接 abmcp serve。查看 {ServeLog.PathName}。");
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
        }
        finally { _connect.Release(); }
    }

    static void Launch()
    {
        var self = Environment.ProcessPath ?? throw new IOException("找不到 abmcp 可执行文件。");
        var start = new ProcessStartInfo(self)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(PipeClient).Assembly.Location);
        start.ArgumentList.Add("serve");
        if (Environment.GetEnvironmentVariable("ABMCP_IDLE_HOURS") is { Length: > 0 } idle)
            start.ArgumentList.Add("--idle-hours=" + idle);
        if (Environment.GetEnvironmentVariable("ABMCP_NO_WARM") == "1")
            start.ArgumentList.Add("--no-warm");
        using var child = Process.Start(start) ?? throw new IOException("启动 abmcp serve 失败。");
    }

    public async Task<CallToolResult> CallAsync(string name, Dictionary<string, JsonElement>? args, CancellationToken ct,
        int timeoutMs = 3_600_000, bool retried = false)
    {
        Connection? connection = null;
        try
        {
            connection = await GetConnectionAsync(ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs) + TimeSpan.FromSeconds(10));
            await using var pipe = NewPipe();
            try { await pipe.ConnectAsync(3000, deadline.Token); }
            catch (TimeoutException) when (_serviceRetiring && !retried)
            {
                // 退役服务已按约定退出（它退出时没有打开的工程）：请求还没发出，重连新服务后照发
                await ForgetAsync(connection);
                return await CallAsync(name, args, ct, timeoutMs, retried: true);
            }
            catch (TimeoutException) { throw new PipeError("server_restarted", ReopenMessage); }
            var lease = connection.Lease;
            var id = Guid.NewGuid().ToString("N");
            await Wire.WriteAsync(pipe, new Request(id, "call", name, args, timeoutMs, lease.Epoch, lease.SessionId, lease.Secret), deadline.Token);
            var response = await Wire.ReadAsync<Response>(pipe, deadline.Token);
            Check(response, id);
            return response.Result?.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions)
                ?? throw new IOException("服务未返回工具结果。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;  // Closing the request pipe cancels queued work without losing the lease.
        }
        catch (OperationCanceledException)
        {
            return Error(name, "request_timeout", "等待服务响应超时。已开始的 SDK 调用仍可能完成，请先读回状态。");
        }
        catch (PipeError e) when (e.FromServer && e.Code == "server_restarted" && _serviceRetiring && !retried && connection is not null)
        {
            // 服务端回的 server_restarted 都是执行前拒绝（旧 epoch 或退役已关门）；退役服务退出时没有打开的工程，换租约重发一次
            await ForgetAsync(connection);
            return await CallAsync(name, args, ct, timeoutMs, retried: true);
        }
        catch (PipeError e)
        {
            if (connection is not null && e.Code is "server_restarted" or "invalid_session")
                await ForgetAsync(connection);
            return Error(name, e.Code, e.Message);
        }
        catch (FrameTooLargeException e)
        {
            return Error(name, "request_too_large", e.Message);
        }
        catch (Exception e) when (connection is not null && e is IOException or JsonException)
        {
            await ForgetAsync(connection);
            return Error(name, "server_restarted", ReopenMessage);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return Error(name, "service_unavailable", $"无法连接 abmcp serve：{e.Message}");
        }
    }

    static void Check(Response response, string id)
    {
        if (response.Id != id) throw new IOException("服务响应 ID 与请求不一致。");
        if (!response.Ok) throw new PipeError(response.Code ?? "request_failed", response.Error ?? "服务请求失败。") { FromServer = true };
    }

    static CallToolResult Error(string name, string code, string message) =>
        Tool.Text(J.S(new { ok = false, tool = name, code, error = message, serveError = true }), true);

    async Task ForgetAsync(Connection expected)
    {
        await _connect.WaitAsync();
        try
        {
            if (ReferenceEquals(_connection, expected))
            {
                _connection = null;
                await expected.Pipe.DisposeAsync();
            }
        }
        finally { _connect.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is { } connection) await ForgetAsync(connection);
    }
}
