using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace RepoManager.Agent;

/// <summary>
/// Gives up on a tool call and tells the agent so with a text result (instead of an exception that would end the turn).
/// The call is abandoned when it has been silent for <paramref name="idle"/> (every MCP progress notification the server
/// sends restarts that clock) or has run for <paramref name="max"/> in total. <see cref="Timeout.InfiniteTimeSpan"/> disables a limit.
/// Also stops waiting for tools that ignore cancellation.
/// </summary>
public sealed class TimeoutAIFunction(McpClientTool inner, TimeSpan idle, TimeSpan max) : DelegatingAIFunction(inner)
{
    private sealed class SyncProgress(Action<ModelContextProtocol.ProgressNotificationValue> onReport) : IProgress<ModelContextProtocol.ProgressNotificationValue>
    {
        public void Report(ModelContextProtocol.ProgressNotificationValue value) => onReport(value);
    }

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        using var hard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hard.CancelAfter(max);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(hard.Token);
        cts.CancelAfter(idle);

        var progress = new SyncProgress(_ => { try { cts.CancelAfter(idle); } catch (ObjectDisposedException) { } });
        var call = inner.WithProgress(progress).InvokeAsync(arguments, cts.Token).AsTask();

        var expired = new TaskCompletionSource();
        using var reg = cts.Token.Register(() => expired.TrySetResult());
        try
        {
            if (await Task.WhenAny(call, expired.Task) == call) return await call;
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

        var why = hard.IsCancellationRequested
            ? $"ran longer than the {max.TotalSeconds:0}s total limit"
            : $"was silent for {idle.TotalSeconds:0}s (no result and no progress)";
        cts.Cancel();
        _ = call.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // observe a late failure
        return $"Error: the tool call {why} and was cancelled. It may have partly completed.";
    }
}
