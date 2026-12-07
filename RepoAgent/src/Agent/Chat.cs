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
        Func<string> model = () => config.ActiveModel;        IChatClient raw;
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
            .UseFunctionInvocation(loggerFactory, f => f.MaximumIterationsPerRequest = 1000)
            .Use(inner => new QueueInjectingChatClient(inner))
            .Use(inner => new ThinkingGateChatClient(inner))
            .Use(inner => new RetryingChatClient(inner))
            .Build();
    }
}

/// <summary>
/// Picks the raw provider client per request based on the model selected in <see cref="AgentConfig"/>, so changing
/// the dropdown takes effect on the next model request without restarting the app. Provider clients are cached per model.
/// </summary>
public sealed class ModelSelectingChatClient(Func<string, IChatClient> clientFactory, Func<string> model) : IChatClient, IDisposable
{
    private readonly ConcurrentDictionary<string, IChatClient> _clients = new();
    private bool _disposed;

    private IChatClient Inner
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _clients.GetOrAdd(model(), clientFactory);
        }
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => Inner.GetResponseAsync(messages, options, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => Inner.GetStreamingResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => Inner.GetService(serviceType, serviceKey);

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

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        for (var attempt = 0; ; attempt++)
        {
            try { return await base.GetResponseAsync(list, options, cancellationToken); }
            catch (Exception ex) when (attempt < Delays.Length && IsTransient(ex))
            {
                await Task.Delay(Delays[attempt], cancellationToken);
            }
        }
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
    public int Max { get; } = max;
    public bool TryTake() => Interlocked.Increment(ref _used) <= Max;
}

/// <summary>
/// Per-request state of <see cref="ThinkingGateChatClient"/>: whether the previous model request of
/// this turn was allowed to reason (the requests alternate, so the model never thinks twice in a row).
/// </summary>
public sealed class ThinkingGateState
{
    private bool _lastAllowedThinking = true; // the first request of a turn reasons
    public bool AllowThinking()
    {
        var allow = !_lastAllowedThinking;
        _lastAllowedThinking = allow;
        return allow;
    }
}

/// <summary>
/// Stops the model from reasoning on two consecutive model requests of one turn: the requests alternate
/// thinking / no-thinking. When a request is gated off, reasoning is removed and provider-native
/// "no thinking" flags are set (Z.AI "thinking.type=disabled", OpenRouter "reasoning.exclude=true"),
/// so models that ignore Microsoft.Extensions.AI's ReasoningOptions are covered too.
/// The state is handed in per call via <see cref="StateKey"/> in ChatOptions.AdditionalProperties.
/// </summary>
public sealed class ThinkingGateChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public const string StateKey = "repoindexer.thinkinggate";

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        options = Gate(options);
        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        options = Gate(options);
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    /// <summary>Alternates per turn: after a request that reasoned, the next one is sent with thinking off.</summary>
    private static ChatOptions? Gate(ChatOptions? options)
    {
        if (options?.AdditionalProperties is not { } props || !props.TryGetValue(StateKey, out var s) || s is not ThinkingGateState state)
            return options;
        options = options.Clone();
        props = options.AdditionalProperties!;
        props.Remove(StateKey); // don't leak our private key to the provider
        if (!state.AllowThinking())
        {
            options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None };
            props["reasoning"] = new System.Text.Json.Nodes.JsonObject { ["exclude"] = true };          // OpenRouter
            props["thinking"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "disabled" };        // Z.AI
        }
        return options;
    }
}

/// <summary>Thrown before the model request that would exceed the cap; the history up to then is complete (tool results included).</summary>
public sealed class IterationLimitException(int max) : Exception($"Iteration limit of {max} model requests reached.");
