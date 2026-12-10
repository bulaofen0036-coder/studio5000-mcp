using System.Threading.Channels;

namespace AbMcp.Server.Serve;

/// <summary>One global consumer. An abandoned SDK call still owns the queue until it really returns.</summary>
public sealed class FifoExecutor : IAsyncDisposable
{
    sealed record Job(Func<Task<object?>> Body, CancellationToken Cancellation, TaskCompletionSource<object?> Completion);
    readonly Channel<Job> _jobs = Channel.CreateBounded<Job>(new BoundedChannelOptions(256)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    readonly Task _worker;
    int _queued;
    public int Queued => Volatile.Read(ref _queued);
    int _running;
    public bool Running => Volatile.Read(ref _running) != 0;
    public FifoExecutor() => _worker = ConsumeAsync();
    public Task<object?> Enqueue(Func<Task<object?>> body, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _queued);
        if (!_jobs.Writer.TryWrite(new(body, ct, tcs)))
        {
            Interlocked.Decrement(ref _queued);
            tcs.SetException(new UserError("服务队列已满或正在关闭，请稍后显式重试"));
        }
        return tcs.Task;
    }
    // Connection cleanup must be admitted even if the tool queue is full.
    public async Task DrainAsync(Func<Task<object?>> body)
    {
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _queued);
        try { await _jobs.Writer.WriteAsync(new(body, CancellationToken.None, completion)); }
        catch { Interlocked.Decrement(ref _queued); throw; }
        await completion.Task;
    }
    async Task ConsumeAsync()
    {
        await foreach (var job in _jobs.Reader.ReadAllAsync())
        {
            Volatile.Write(ref _running, 1);
            Interlocked.Decrement(ref _queued);
            try
            {
                job.Cancellation.ThrowIfCancellationRequested();
                job.Completion.TrySetResult(await job.Body());
            }
            catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
            { job.Completion.TrySetCanceled(job.Cancellation); }
            catch (Exception e) { job.Completion.TrySetException(e); }
            finally { Volatile.Write(ref _running, 0); }
        }
    }
    public async ValueTask DisposeAsync() { _jobs.Writer.TryComplete(); await _worker; }
}
