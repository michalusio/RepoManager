using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using RepoAgent.Agent;

namespace RepoAgent.Tests;

/// <summary>One captured call to the model: the messages and the <see cref="ChatOptions"/> the run loop sent.</summary>
internal sealed record CapturedRequest(IList<ChatMessage> Messages, ChatOptions? Options);

/// <summary>
/// A scriptable stub <see cref="IChatClient"/> in the same spirit as the other test doubles in this project:
/// no transport, no network. Every request is captured for assertions, and each call to the model is answered
/// from a queue of scripted update streams (one <see cref="Enqueue"/> per expected call).
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly object _lock = new();
    private readonly Queue<Func<IList<ChatResponseUpdate>>> _scripts = new();
    private readonly Queue<string> _responses = new(); // non-streaming GetResponseAsync answers (compaction)

    /// <summary>Requests in call order (the messages as they were handed to the client).</summary>
    public List<CapturedRequest> Requests { get; } = [];

    /// <summary>Queues the streamed response for the next call to the model.</summary>
    public void Enqueue(params ChatResponseUpdate[] updates) { lock (_lock) _scripts.Enqueue(() => updates); }

    /// <summary>Queues the answer for the next non-streaming call to the model (used by compaction).</summary>
    public void EnqueueResponse(string text) { lock (_lock) _responses.Enqueue(text); }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            Requests.Add(new([.. messages], options));
            if (!_responses.TryDequeue(out var text))
                throw new InvalidOperationException("no scripted response was queued for this model call");
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Func<IList<ChatResponseUpdate>> script;
        lock (_lock)
        {
            Requests.Add(new([.. messages], options));
            if (!_scripts.TryDequeue(out script!))
                throw new InvalidOperationException("no scripted response was queued for this model call");
        }
        return Stream(script(), cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(IList<ChatResponseUpdate> updates, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var u in updates)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return u;
        }
    }
}

/// <summary>Builders for the scripted stream chunks.</summary>
internal static class Updates
{
    public static ChatResponseUpdate Text(string text)
        => new(ChatRole.Assistant, new List<AIContent> { new TextContent(text) });

    public static ChatResponseUpdate Reasoning(string? text)
        => new(ChatRole.Assistant, new List<AIContent> { new TextReasoningContent(text!) });

    public static ChatResponseUpdate Call(string callId, string name)
        => new(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent(callId, name, new Dictionary<string, object?>()) });

    public static ChatResponseUpdate Call(string callId, string name, Dictionary<string, object?> args)
        => new(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent(callId, name, args) });
}

/// <summary>
/// A session wired like the app wires one (host + config + stub client), with its own throwaway settings
/// and working directories. Runs are fire-and-forget in <see cref="AgentSession"/>, so <see cref="Send"/>
/// waits until the session is idle again.
/// </summary>
internal sealed class SessionHarness : IDisposable
{
    private readonly ToolsFixture _fx = new();
    private readonly ChatHost _host;

    public ScriptedChatClient Client { get; } = new();
    public AgentConfig Config => _fx.Config;
    /// <summary>The fixture's throwaway working directory: write files here for Read/Glob calls.</summary>
    public ToolsFixture Fx => _fx;
    public AgentSession Session { get; }

    public SessionHarness(Action<RepoAgent.Configuration.ChatOptions>? configureChat = null, bool withToolLoop = false)
    {
        var opts = TestSupport.Opts(configure: configureChat);
        var tokens = new TokenCounter(noTokenizer: true); // estimate only: deterministic token counts in tests
        // withToolLoop wires the production pipeline around the stub client, so scripted tool calls are
        // actually executed (and queue injection / the request cap behave like in the app). Without it the
        // raw stub is used, which is what the reasoning/effort tests capture.
        var chat = withToolLoop
            ? new ChatClientBuilder(Client)
                .UseFunctionInvocation(loggerFactory: null, f => f.MaximumIterationsPerRequest = 1000)
                .Use(inner => new QueueInjectingChatClient(inner))
                .Build()
            : Client;
        _host = new ChatHost(_fx.Config, chat, tokens, opts);
        Session = new AgentSession("test-" + Guid.NewGuid().ToString("N")[..8], "Test session", null, _host, _fx.Config, chat, tokens, opts);
    }

    /// <summary>Sends one user message and waits for the run to finish; returns what the tab shows.</summary>
    public IReadOnlyList<ChatItem> Send(string text)
    {
        Session.Send(text);
        WaitForIdle();
        return Session.Snapshot().View;
    }

    public void WaitForIdle()
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (!Session.Snapshot().Busy) return;
            Thread.Sleep(5);
        }
        throw new TimeoutException("the session run did not finish");
    }

    public void Dispose()
    {
        try { File.Delete(_host.ChatFile(Session.Id)); } catch { /* best effort, like the app */ }
        _fx.Dispose();
    }
}