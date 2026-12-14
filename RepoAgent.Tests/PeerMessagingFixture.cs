using Microsoft.Extensions.AI;
using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>
/// Serializes the C1 peer-messaging tests: ChatHost persists its chat index under LocalAppData, shared by every
/// host instance, so the tests of one class must not race the tests of another.
/// </summary>
[CollectionDefinition("C1PeerMessaging")]
public sealed class C1PeerMessagingCollection { }

/// <summary>Chat client that answers with nothing: the peer tests never need a model turn.</summary>
internal sealed class PeerChatClientStub : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new ChatResponse(new List<ChatMessage>()));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        yield break;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

/// <summary>A <see cref="ChatHost"/> over a throwaway <see cref="AgentConfig"/>, with helpers to drive the messaging tools.</summary>
internal sealed class PeerHostFixture : IDisposable
{
    private readonly ToolsFixture _fx = new();

    public PeerHostFixture() : this(new PeerChatClientStub()) { }

    public PeerHostFixture(IChatClient client) => Host = new ChatHost(_fx.Config, client, new TokenCounter(TestSupport.Opts()), TestSupport.Opts());

    public ChatHost Host { get; }
    public AgentConfig Config => _fx.Config;

    /// <summary>Adds a top-level session and names it (names are how sessions address each other).</summary>
    public AgentSession Add(string name)
    {
        var s = Host.AddChat();
        Host.Rename(s.Id, name);
        return s;
    }

    public IReadOnlyDictionary<string, AIFunction> Tools(AgentSession me) => Host.SessionFunctions(me);

    public Task<string> Broadcast(AgentSession me, string text)
        => Call(Tools(me)["Broadcast"], ("text", text));

    /// <summary>Invokes the private Broadcast directly: without a group the tool itself does not exist.</summary>
    public string BroadcastRaw(AgentSession me, string text)
        => (string)typeof(ChatHost).GetMethod("Broadcast",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(Host, [me, text])!;

    public Task<string> Send(AgentSession me, string to, string text, int wait = 0)
        => Call(Tools(me)["SendMessage"], ("to", to), ("text", text), ("wait_seconds", wait));

    public Task<string> Reply(AgentSession me, string messageId, string text)
        => Call(Tools(me)["Reply"], ("message_id", messageId), ("text", text));

    /// <summary>Invokes one built-in messaging tool the way the run loop does and returns its text result.</summary>
    public static Task<string> Call(AIFunction f, params (string Key, object? Value)[] args)
    {
        var named = new Dictionary<string, object?>();
        foreach (var (k, v) in args) named[k] = v;
        return InvokeAsync(f, named);
    }

    private static async Task<string> InvokeAsync(AIFunction f, Dictionary<string, object?> args)
        => AgentSession.ResultText(await f.InvokeAsync(new AIFunctionArguments(args)));

    /// <summary>Everything shown in the tab plus the messages waiting in its queue.</summary>
    public static List<ChatItem> Items(AgentSession s)
    {
        var snap = s.Snapshot();
        return [.. snap.View, .. snap.Queued];
    }

    public static ChatItem? Last(AgentSession s, string kind) => Items(s).LastOrDefault(i => i.Kind == kind);

    /// <summary>Nothing waits for the user's decision now that first-contact approval is gone.</summary>
    public static bool NothingHeld(AgentSession s) => Items(s).All(i => i.Kind != "peer ask");

    /// <summary>Polls until the condition holds (tool invocations may start asynchronously).</summary>
    public static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until) Assert.Fail("expected condition was not reached in time");
            Thread.Sleep(10);
        }
    }

    /// <summary>Brings a session's conversation depth to <paramref name="hop"/> with a fabricated incoming message.</summary>
    public static void RaiseHop(AgentSession s, int hop)
    {
        s.ReceivePeer(new PeerMessage("hop" + Guid.NewGuid().ToString("N")[..8], "ghost", "Ghost", s.Id,
            "ping", hop, null, DateTime.UtcNow));
        WaitUntil(() => s.CurrentHop >= hop);
    }

    /// <summary>The message id a successful SendMessage result reports.</summary>
    public static string SentId(string sendResult)
        => sendResult.Split(' ')[1]; // "Message {id} sent to ..."

    /// <summary>The message id a received message's header reports ("Message id: {id}.").</summary>
    public static string MessageIdOf(string wire)
    {
        const string marker = "Message id: ";
        var at = wire.IndexOf(marker, StringComparison.Ordinal);
        return wire[(at + marker.Length)..].Split('.', ' ')[0];
    }

    public void Dispose()
    {
        foreach (var c in Host.Chats.ToList()) Host.Close(c.Id);
        _fx.Dispose();
    }
}