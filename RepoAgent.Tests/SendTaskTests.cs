using Microsoft.Extensions.AI;
using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>SendTask: validation, the blocklist, and the history reset on delivery.</summary>
[Collection("C1PeerMessaging")]
public class SendTaskTests : IDisposable
{
    private readonly PeerHostFixture _fx = new();
    public void Dispose() => _fx.Dispose();

    private Task<string> SendTask(AgentSession from, string to, string task)
        => PeerHostFixture.Call(_fx.Tools(from)["SendTask"], ("to", to), ("task", task));

    // ------------------------------------------------- validation (same paths as SendMessage)

    [Fact]
    public async Task SendTaskToUnknownTargetIsAnError()
    {
        var alice = _fx.Add("Alice");
        Assert.Equal("Error: no session named or with id \"Nobody\". Use ListSessions.", await SendTask(alice, "Nobody", "do it"));
    }

    [Fact]
    public async Task SendTaskToOwnSessionIsAnError()
    {
        var alice = _fx.Add("Alice");
        Assert.Equal("Error: that is your own session.", await SendTask(alice, alice.Title, "do it"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \t")]
    public async Task SendTaskWithEmptyTextIsAnError(string text)
    {
        var alice = _fx.Add("Alice");
        _fx.Add("Bob");
        Assert.Equal("Error: the task is empty.", await SendTask(alice, "Bob", text));
    }

    [Fact]
    public async Task SendTaskOver8000CharsIsAnError()
    {
        var alice = _fx.Add("Alice");
        _fx.Add("Bob");
        Assert.Equal("Error: the task is too long (max 8000 characters).", await SendTask(alice, "Bob", new string('x', 8001)));
    }

    [Fact]
    public async Task SendTaskBlockedByUserIsRefused()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");

        // The user blocks the direction from Alice to Bob — every later task is refused.
        Block(alice, bob);

        Assert.Equal("Error: the user blocked messages from you to \"Bob\".", await SendTask(alice, "Bob", "second"));
        Assert.Empty(PeerHostFixture.Items(bob).Where(i => i.Kind is "peer task" or "peer"));
    }

    // ------------------------------------------------- delivery

    [Fact]
    public async Task FirstSendTaskIsDeliveredImmediately()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");

        var result = await SendTask(alice, "Bob", "the task");
        Assert.StartsWith("Task ", result);
        Assert.DoesNotContain("approve", result);
        PeerHostFixture.WaitUntil(() => History(bob).Count > 0);
        var item = PeerHostFixture.Last(bob, "peer task");
        Assert.NotNull(item);
        Assert.Equal(1, History(bob).Count);
        Assert.Contains("the task", History(bob)[0].Text);
        Assert.Contains("Task from session", History(bob)[0].Text);
    }

    // ------------------------------------------------- delivery: history reset

    [Fact]
    public async Task SendTaskClearsHistoryQueueAndCountersAndRootsTheTask()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");

        // Give Bob a conversation and a deep peer chain (hop + autonomous-turn counters).
        bob.Send("earlier work");
        PeerHostFixture.RaiseHop(bob, 6);
        Assert.True(bob.CurrentHop > 0);

        Assert.StartsWith("Task ", await SendTask(alice, "Bob", "do the thing"));
        PeerHostFixture.WaitUntil(() => History(bob).Count > 0 && PeerHostFixture.Last(bob, "peer task") is not null);

        // The old history is gone; the task message is the single new root.
        var history = History(bob);
        var item = Assert.Single(history);
        Assert.Equal(ChatRole.User, item.Role);
        Assert.Contains("Task from session \"Alice\"", item.Text);
        Assert.Contains("do the thing", item.Text);
        // The view shows only the task; the old user turn went with the reset.
        Assert.NotNull(PeerHostFixture.Last(bob, "peer task"));
        Assert.Null(PeerHostFixture.Last(bob, "user"));
        Assert.Equal(0, bob.CurrentHop); // the task starts a fresh chain
    }

    [Fact]
    public async Task SystemPromptAndToolsSurviveTheReset()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");

        Assert.StartsWith("Task ", await SendTask(alice, "Bob", "the task"));
        PeerHostFixture.WaitUntil(() => History(bob).Count > 0 && PeerHostFixture.Last(bob, "peer task") is not null);

        // The system prompt is never part of the history: every run rebuilds it from the config,
        // so the reset cannot lose it. The task sits in the history the run will combine with that prompt.
        var sys = _fx.Config.FullSystemPromptFor(bob);
        Assert.False(string.IsNullOrWhiteSpace(sys));
        var item = Assert.Single(History(bob));
        Assert.NotEqual(ChatRole.System, item.Role);
        Assert.Contains("the task", item.Text);
        // Tool definitions come from the config too, rebuilt per request.
        Assert.Contains("SendTask", _fx.Config.ToolsFor(bob).Select(t => t.Name).ToArray());
    }

    // ------------------------------------------------- delivery starts a run (regression: the run was never started)

    [Fact]
    public async Task DeliveredTaskStartsARunThatCompletes()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");

        Assert.StartsWith("Task ", await SendTask(alice, "Bob", "do the thing"));

        // Claim() marks the session busy inside the lock; StartRun(1) must follow or the session spins forever.
        // The stub client returns an empty response, so the run ends and Busy clears again.
        PeerHostFixture.WaitUntil(() => !bob.Busy);
        Assert.True(History(bob).Count > 0);
    }

    // ------------------------------------------------- busy receiver

    [Fact]
    public async Task SendTaskToABusySessionIsRefused()
    {
        // A host whose client never answers: any run on its session stays busy.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busyFx = new PeerHostFixture(new BlockedChatClientStub(release.Task));
        try
        {
            var bob = busyFx.Add("Bob");
            var planner = busyFx.Add("Planner");
            bob.Send("run that never finishes");
            PeerHostFixture.WaitUntil(() => bob.Busy);

            var result = await PeerHostFixture.Call(busyFx.Tools(planner)["SendTask"], ("to", "Bob"), ("task", "the task"));
            Assert.StartsWith("Error: \"Bob\" is busy", result);
            Assert.Empty(PeerHostFixture.Items(bob).Where(i => i.Kind == "peer task"));
            Assert.Contains("run that never finishes", PeerHostFixture.Items(bob).Single(i => i.Kind == "user").Text); // history intact

            release.TrySetResult(); // let the run finish before disposal
            PeerHostFixture.WaitUntil(() => !bob.Busy);
        }
        finally { busyFx.Dispose(); }
    }

    // ------------------------------------------------- helpers

    private static List<ChatMessage> History(AgentSession s) => s.Snapshot().History;

    /// <summary>Marks the direction as user-blocked, as the Block button in the recipient's tab would.</summary>
    private void Block(AgentSession from, AgentSession to)
        => _fx.Host.BlockPeer(
            new PeerMessage("seed" + Guid.NewGuid().ToString("N")[..8], from.Id, from.Title, to.Id, "seed", 1, null, DateTime.UtcNow));
}

/// <summary>A chat client whose response never arrives until the given task completes, so runs stay busy.</summary>
internal sealed class BlockedChatClientStub(Task until) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        await until.WaitAsync(cancellationToken);
        return new(new List<ChatMessage>());
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await until.WaitAsync(cancellationToken);
        yield break;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
