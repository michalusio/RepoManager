using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class IndexQueueTests
{
    private static readonly IndexRequest Request = new("/repo", "/repo/wt");
    private static readonly IndexRequest OtherRequest = new("/repo", "/repo/other");

    private static async Task<WorkItem> NextAsync(IndexQueue queue, int timeoutMs = 3000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        await using var e = queue.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e.MoveNextAsync());
        return e.Current;
    }

    [Fact]
    public async Task EnqueuedRequestIsDeliveredToTheConsumer()
    {
        var queue = new IndexQueue();
        queue.Enqueue(Request, TimeSpan.Zero);

        var item = await NextAsync(queue);

        Assert.Equal(Request, item.Request);
        Assert.Empty(item.Waiters);
    }

    [Fact]
    public async Task DuplicateEnqueuesAreDebouncedToOneItem()
    {
        var queue = new IndexQueue();
        queue.Enqueue(Request, TimeSpan.FromSeconds(30));
        queue.Enqueue(Request, TimeSpan.FromSeconds(30));
        queue.Enqueue(Request, TimeSpan.Zero); // restarts the timer; fires immediately

        var item = await NextAsync(queue);

        Assert.Equal(Request, item.Request);
        await Task.Delay(100);
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public async Task EnqueueAndWaitCompletesAfterTheRunIsHandedOut()
    {
        var queue = new IndexQueue();
        var waiter = queue.EnqueueAndWait(Request);

        var item = await NextAsync(queue);
        Assert.Single(item.Waiters);

        // The worker completing the item completes the waiter's task.
        item.Waiters[0].SetResult();
        await waiter.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task EnqueueAndWaitSkipsTheDebounce()
    {
        var queue = new IndexQueue();
        queue.Enqueue(Request, TimeSpan.FromSeconds(30)); // debounced, would fire in 30s

        var waiter = queue.EnqueueAndWait(OtherRequest);
        var item = await NextAsync(queue);

        // The waited-on request jumps the queue instead of waiting out the debounce.
        Assert.Equal(OtherRequest, item.Request);
        item.Waiters[0].SetResult();
        await waiter.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task UrgentItemsAreServedBeforeNormalOnes()
    {
        var queue = new IndexQueue();
        queue.Enqueue(Request, TimeSpan.Zero);
        await Task.Delay(100); // let the debounced item enter the normal queue

        var waiter = queue.EnqueueAndWait(OtherRequest);

        // Wait until both items have fired (both are counted): the urgent one must be enqueued
        // before the consumer dequeues, otherwise the race with Task.Delay(0) is lost.
        while (queue.PendingCount < 2) await Task.Delay(10);
        var first = await NextAsync(queue);

        Assert.Equal(OtherRequest, first.Request);
        first.Waiters[0].SetResult();
        await waiter.WaitAsync(TimeSpan.FromSeconds(3));

        var second = await NextAsync(queue);
        Assert.Equal(Request, second.Request);
    }

    [Fact]
    public async Task EnqueueAndWaitFaultsWhenTheRunFaults()
    {
        var queue = new IndexQueue();
        var waiter = queue.EnqueueAndWait(Request);

        var item = await NextAsync(queue);
        item.Waiters[0].SetException(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => waiter);
    }

    [Fact]
    public async Task EnqueueAndWaitDoesNotFireTwiceForTheSameRequest()
    {
        var queue = new IndexQueue();
        var w1 = queue.EnqueueAndWait(Request);
        var w2 = queue.EnqueueAndWait(Request);

        var item = await NextAsync(queue);
        Assert.Equal(2, item.Waiters.Count);

        foreach (var tcs in item.Waiters) tcs.SetResult();
        await Task.WhenAll(w1, w2).WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task ReadingCancelsQuietlyOnShutdown()
    {
        var queue = new IndexQueue();
        using var cts = new CancellationTokenSource();

        var task = Task.Run(async () =>
        {
            await foreach (var _ in queue.ReadAllAsync(cts.Token)) { }
        });

        cts.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(3)); // completes without throwing
    }
}