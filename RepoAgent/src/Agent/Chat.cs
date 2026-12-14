using System.ClientModel;
using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using OllamaSharp;
using Microsoft.Extensions.Logging;
using OpenAI;
using CfgChatOptions = RepoAgent.Configuration.ChatOptions;

namespace RepoAgent.Agent;

public static class ChatClientFactory
{
    /// <summary>OpenTelemetry ActivitySource/Meter name; add it to a tracer/meter provider to export.</summary>
    public const string SourceName = "RepoAgent.Agent";

    /// <summary>The provider client wrapped with automatic MCP/function tool invocation.</summary>
    public static IChatClient Create(CfgChatOptions o, AgentConfig config, ILoggerFactory loggerFactory)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(10, o.RequestTimeoutSeconds));
        // The model comes from ChatOptions.Model (set per session from its profile); null falls back to the config default.
        Func<string> model = () => config.ActiveModel;
        IChatClient raw;
        if (o.Provider == "Ollama")
        {
            var http = new HttpClient { BaseAddress = new Uri(o.Endpoint), Timeout = timeout };
            raw = new ModelSelectingChatClient(m => new OllamaApiClient(http, m), model);
        }
        else
        {
            var key = string.IsNullOrWhiteSpace(o.ApiKey) ? "not-needed" : o.ApiKey.Trim();
            var client = new OpenAIClient(new ApiKeyCredential(key),
                new OpenAIClientOptions { Endpoint = new Uri(o.Endpoint), NetworkTimeout = timeout });
            // ModelSelectingChatClient: the provider client is created per model on demand, so the selection can change per request.
            raw = new ModelSelectingChatClient(m => client.GetChatClient(m).AsIChatClient(), model);
        }
        // Builder order: first = outermost. The injector sits INSIDE function invocation so it sees every model request
        // of the tool loop (the "next window" after tool results are ready).
        // Logging/telemetry are outermost: they see the whole tool loop. Our own per-turn request cap (see
        // QueueInjectingChatClient) governs, so the library's iteration limit is set out of the way.
        return new ChatClientBuilder(raw)
            .UseLogging(loggerFactory)
            .UseOpenTelemetry(loggerFactory, SourceName)
            .UseFunctionInvocation(loggerFactory, f =>
            {
                // Reads (Read/Glob/Grep/peer tools) run in parallel; Edit/Write/Run serialize themselves on
                // BuiltInTools._mutating, so concurrent invocation is safe for them too.
                f.AllowConcurrentInvocation = true;
                f.MaximumIterationsPerRequest = 1000;
            })
            .Use(inner => new QueueInjectingChatClient(inner))
            .Use(inner => new RetryingChatClient(inner))
            .Build();
    }
}

/// <summary>
/// Picks the raw provider client per request based on the model selected in <see cref="AgentConfig"/>, so changing
/// the dropdown takes effect on the next model request without restarting the app. Per-request ChatOptions.Model
/// (a session's profile model) takes precedence; provider clients are cached per model.
/// </summary>
public sealed class ModelSelectingChatClient(Func<string, IChatClient> clientFactory, Func<string> model) : IChatClient, IDisposable
{
    private readonly ConcurrentDictionary<string, IChatClient> _clients = new();
    private bool _disposed;

    private IChatClient InnerFor(ChatOptions? options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // A session's profile may pin its own model; without one the global selection applies.
        var m = !string.IsNullOrWhiteSpace(options?.ModelId) ? options!.ModelId! : model();
        return _clients.GetOrAdd(m, clientFactory);
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => InnerFor(options).GetResponseAsync(messages, options, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => InnerFor(options).GetStreamingResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType == typeof(ModelSelectingChatClient) ? this : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var c in _clients.Values) c.Dispose();
        _clients.Clear();
    }
}

/// <summary>
/// Retries transient model-request failures (429/5xx/timeouts, connection resets) with exponential backoff
/// (1s, 2s, 4s; ~3 attempts after the first failure). Only the raw provider call is retried: tool calls made
/// by the layers above are never re-run (they may have side effects); a failure that survives the retries
/// propagates and the turn ends, as before.
/// </summary>
public sealed class RetryingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private static readonly TimeSpan[] Delays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    /// <summary>Upper bound for honoring a server Retry-After header, so a bad value cannot stall a session for minutes.</summary>
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);
    private static readonly Random Jitter = Random.Shared;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        for (var attempt = 0; ; attempt++)
        {
            try { return await base.GetResponseAsync(list, options, cancellationToken); }
            catch (Exception ex) when (attempt < Delays.Length && IsTransient(ex))
            {
                var delay = DelayFor(ex, attempt);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Honors Retry-After (clamped to <see cref="MaxRetryAfter"/>) when the failure carries one, e.g. a 429
    /// surfaced as ClientResultException/RequestFailedException; otherwise exponential backoff with
    /// ±40% jitter so concurrent sessions desynchronize instead of retrying in lockstep.
    /// </summary>
    private static TimeSpan DelayFor(Exception ex, int attempt)
    {
        if (TryGetRetryAfter(ex, out var retryAfter))
            return retryAfter > MaxRetryAfter ? MaxRetryAfter : retryAfter;
        var baseSeconds = Delays[attempt].TotalSeconds;
        return TimeSpan.FromSeconds(baseSeconds * (0.6 + 0.8 * Jitter.NextDouble())); // ±40% jitter
    }

    private static bool TryGetRetryAfter(Exception ex, out TimeSpan delay)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var headers = (e switch
            {
                System.ClientModel.ClientResultException cre => cre.GetRawResponse()?.Headers,
                _ => null,
            });
            if (headers is null) continue;
            if (headers.TryGetValue("Retry-After", out var v) &&
                (int.TryParse(v, out var secs) || int.TryParse(v?.Split(',')[0].Trim(), out secs)) && secs > 0)
            {
                delay = TimeSpan.FromSeconds(secs);
                return true;
            }
        }
        delay = default;
        return false;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Streaming is not retried: once bytes have reached the UI, replaying them would duplicate output.
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    private static bool IsTransient(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case HttpRequestException:          return true;  // connection reset, DNS hiccup, 502/503 from a gateway
                case System.ClientModel.ClientResultException cre:
                    // 429 rate limit and 5xx server errors: transient, and 429 carries Retry-After.
                    var s = cre.GetRawResponse()?.Status;
                    if (s is 429 or >= 500 and < 600) return true;
                    continue;
                case TimeoutException:              return true;
                case TaskCanceledException tce when !tce.CancellationToken.IsCancellationRequested:
                                                    return true;  // HttpClient timeout, not the user pressing Stop
                case IOException:                   return true;  // mid-body disconnect
                default: continue;
            }
        }
        return false;
    }
}

/// <summary>
/// Lets the user talk while the agent is working: before every request to the model, messages the user queued in
/// the meantime are appended (so they arrive right after the tool results the model is waiting for).
/// The queue is handed in per call as <see cref="DrainKey"/> in <see cref="ChatOptions.AdditionalProperties"/>.
/// </summary>
public sealed class QueueInjectingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public const string DrainKey = "repoindexer.drain";
    public const string LimitKey = "repoindexer.limit";

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        (messages, options) = Prepare(messages, options);
        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        (messages, options) = Prepare(messages, options);
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    private static (IEnumerable<ChatMessage>, ChatOptions?) Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var props = options?.AdditionalProperties;
        if (props is null || !(props.ContainsKey(DrainKey) || props.ContainsKey(LimitKey)))
            return (messages, options);

        // Checked before queued messages are drained, so a stopped turn leaves them queued.
        if (props.TryGetValue(LimitKey, out var l) && l is RequestLimit limit && !limit.TryTake())
            throw new IterationLimitException(limit.Max);

        var list = messages.ToList();
        if (props.TryGetValue(DrainKey, out var d) && d is Func<ChatMessage?> drain)
            while (drain() is { } queued) list.Add(queued);

        // Don't leak our private keys to the provider as extra request fields.
        options = options!.Clone();
        options.AdditionalProperties!.Remove(DrainKey);
        options.AdditionalProperties.Remove(LimitKey);
        return (list, options);
    }
}

/// <summary>Model requests allowed in one turn (one user message, including its tool loop).</summary>
public sealed class RequestLimit(int max)
{
    private int _used;
    private volatile bool _exhausted; // a flag, not an int.MaxValue write: Increment would wrap negative
    public int Max { get; } = max;
    public bool TryTake() => !_exhausted && Interlocked.Increment(ref _used) <= Max;
    /// <summary>Stop the turn on the next model request (mid-run context budget guard).</summary>
    public void Exhaust() => _exhausted = true;
}

/// <summary>Thrown before the model request that would exceed the cap; the history up to then is complete (tool results included).</summary>
public sealed class IterationLimitException(int max) : Exception($"Iteration limit of {max} model requests reached.");
