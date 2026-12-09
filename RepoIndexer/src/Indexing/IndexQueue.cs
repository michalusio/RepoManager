namespace RepoIndexer.Indexing;

/// <summary>
/// <c>WorktreePath == null</c> means "reconcile the whole repository": re-discover worktrees, then schedule a
/// re-scan of each one.
/// </summary>
public sealed record IndexRequest(string RepoPath, string? WorktreePath);

/// <summary>A request handed to the worker, plus everyone waiting for it to finish.</summary>
public sealed record WorkItem(IndexRequest Request, IReadOnlyList<TaskCompletionSource> Waiters);

/// <summary>
/// Debouncing, de-duplicating work queue between the watchers / MCP tools and the single indexing worker.
///
/// Two kinds of callers:
/// - <see cref="Enqueue"/>: fire-and-forget, debounced (file-system events).
/// - <see cref="EnqueueAndWait"/>: "make the index reflect the disk as of *now*, then tell me" (MCP queries).
///   Skips the debounce and jumps ahead of non-waited work.
///
/// Correctness of the second kind: a waiter is attached to the pending entry and handed to the worker together
/// with the request, at the moment the entry fires. The worker only starts snapshotting after that, so every edit
/// that happened before <see cref="EnqueueAndWait"/> returned its task is visible to that run. Waiters that
/// arrive while a run is already in flight create a fresh entry and get a fresh run.
/// </summary>
public sealed class IndexQueue
{
    private sealed class Pending
    {
        public CancellationTokenSource Timer = new();
        public readonly List<TaskCompletionSource> Waiters = [];
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<IndexRequest, Pending> _pending = new();
    private readonly Queue<WorkItem> _urgent = new();
    private readonly Queue<WorkItem> _normal = new();
    private readonly SemaphoreSlim _signal = new(0);

    /// <summary>Number of items ready to be served to the consumer (not those still inside a debounce delay).</summary>
    public int PendingCount
    {
        get { lock (_gate) return _urgent.Count + _normal.Count; }
    }

    /// <summary>Schedules <paramref name="request"/>; a repeat within <paramref name="debounce"/> restarts the timer.</summary>
    public void Enqueue(IndexRequest request, TimeSpan debounce = default) => Schedule(request, debounce, waiter: null);

    /// <summary>Completes after a run that started *after this call* has processed the request (or faulted).</summary>
    public Task EnqueueAndWait(IndexRequest request)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Schedule(request, TimeSpan.Zero, tcs);
        return tcs.Task;
    }

    private void Schedule(IndexRequest request, TimeSpan delay, TaskCompletionSource? waiter)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(request, out var pending))
            {
                pending = new Pending();
                _pending[request] = pending;
            }
            else
            {
                pending.Timer.Cancel(); // no Dispose: the timer task may still be observing the token
                pending.Timer = new CancellationTokenSource();
            }

            if (waiter is not null) pending.Waiters.Add(waiter);

            // Someone is waiting -> never let a later debounced event postpone the run.
            var effectiveDelay = pending.Waiters.Count > 0 ? TimeSpan.Zero : delay;
            var token = pending.Timer.Token;
            var p = pending;

            _ = Task.Delay(effectiveDelay, token).ContinueWith(t =>
            {
                if (!t.IsCanceled) Fire(request, p);
            }, TaskScheduler.Default);
        }
    }

    private void Fire(IndexRequest request, Pending pending)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(request, out var current) || !ReferenceEquals(current, pending)) return;
            _pending.Remove(request);

            var item = new WorkItem(request, pending.Waiters.ToArray());
            (item.Waiters.Count > 0 ? _urgent : _normal).Enqueue(item);
        }
        _signal.Release();
    }

    /// <summary>Single consumer. Urgent (waited-on) items are always served before normal ones.</summary>
    public async IAsyncEnumerable<WorkItem> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            try { await _signal.WaitAsync(ct); }
            catch (OperationCanceledException) { yield break; } // shutdown: end the stream quietly
            WorkItem item;
            lock (_gate) item = _urgent.Count > 0 ? _urgent.Dequeue() : _normal.Dequeue();
            yield return item;
        }
    }
}
