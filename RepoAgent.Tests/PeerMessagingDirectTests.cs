using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>SendMessage and Reply: resolution, error paths, waiting/whispering, deadlock refusal, redaction.</summary>
[Collection("C1PeerMessaging")]
public class PeerMessagingDirectTests : IDisposable
{
    private readonly PeerHostFixture _fx = new();
    public void Dispose() => _fx.Dispose();

    // ------------------------------------------------- SendMessage resolution

    [Fact]
    public async Task SendMessageResolvesTargetByNameOrId()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);

        var byName = await _fx.Send(alice, "Bob", "hello name");
        var byId = await _fx.Send(alice, bob.Id, "hello id");

        Assert.StartsWith("Message ", byName);
        Assert.Contains("sent to \"Bob\"", byName);
        Assert.StartsWith("Message ", byId);
        Assert.Equal(2, PeerHostFixture.Items(bob).Count(i => i.Kind == "peer" && i.Text.Contains("hello")));
    }

    [Fact]
    public async Task SendMessageToUnknownTargetIsAnError()
    {
        var alice = _fx.Add("Alice");
        var result = await _fx.Send(alice, "Nobody", "hi");
        Assert.Equal("Error: no session named or with id \"Nobody\". Use ListSessions.", result);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("name")]
    public async Task SendMessageToOwnSessionIsAnError(string how)
    {
        var alice = _fx.Add("Alice");
        var result = await _fx.Send(alice, how == "id" ? alice.Id : alice.Title, "hi");
        Assert.Equal("Error: that is your own session.", result);
    }

    // ------------------------------------------------- SendMessage validation

    [Theory]
    [InlineData("")]
    [InlineData("  \t")]
    public async Task SendMessageWithEmptyTextIsAnError(string text)
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        Assert.Equal("Error: the message is empty.", await _fx.Send(alice, "Bob", text));
    }

    [Fact]
    public async Task SendMessageOver8000CharsIsAnError()
    {
        var alice = _fx.Add("Alice");
        _fx.Add("Bob");
        Assert.Equal("Error: the message is too long (max 8000 characters).",
            await _fx.Send(alice, "Bob", new string('x', 8001)));
    }

    [Fact]
    public async Task SendMessageAtHopLimitIsAnError()
    {
        var alice = _fx.Add("Alice");
        _fx.Add("Bob");
        PeerHostFixture.RaiseHop(alice, 10);

        var result = await _fx.Send(alice, "Bob", "hi");
        Assert.StartsWith("Error:", result);
        Assert.Contains("gone on long enough", result);
    }

    [Fact]
    public async Task SendMessageBlockedByUserIsRefused()
    {
        var alice = _fx.Add("Alice");
        _fx.Add("Bob");

        // First contact is held; the user blocks it — which blocks the whole direction from now on.
        var bob = _fx.Host.Chats.Single(c => c.Title == "Bob");
        var pending = _fx.Send(alice, "Bob", "first", wait: 10);
        PeerHostFixture.WaitUntil(() => PeerHostFixture.Held(bob) is not null);
        var held = PeerHostFixture.Held(bob);
        Assert.NotNull(held);
        _fx.Host.ResolvePeerRequest(held!, PeerChoice.Block);

        Assert.Equal("The user blocked this message; it was not delivered.", await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Error: the user blocked messages from you to \"Bob\".", await _fx.Send(alice, "Bob", "second"));
    }

    // ------------------------------------------------- waiting

    [Fact]
    public async Task NegativeWaitSecondsIsClampedToNoWait()
    {
        var alice = _fx.Add("Alice");
        _fx.Add("Bob");
        PreApprove(alice, _fx.Host.Chats.Single(c => c.Title == "Bob"));

        var result = await _fx.Send(alice, "Bob", "hi", wait: -5); // would hang 600s+ if not clamped to 0
        Assert.StartsWith("Message ", result);
        Assert.Contains("sent to \"Bob\"", result);
    }

    [Fact]
    public async Task WaitingSendMessageCompletesWithTheReplyText()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);

        var pending = _fx.Send(alice, "Bob", "question", wait: 30);
        PeerHostFixture.WaitUntil(() => PeerHostFixture.Items(bob).Any(i => i.Kind == "peer" && i.Text.EndsWith("question")));
        var id = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);

        Assert.Equal("Reply sent.", await _fx.Reply(bob, id, "the answer"));
        Assert.Equal("Reply from \"Bob\":\nthe answer", await pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ReplyWakesExactlyOneWaiter()
    {
        var alice = _fx.Add("Alice");
        var carol = _fx.Add("Carol");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);
        PreApprove(carol, bob);

        var waitingA = _fx.Send(alice, "Bob", "from A", wait: 30);
        var waitingC = _fx.Send(carol, "Bob", "from C", wait: 30);
        PeerHostFixture.WaitUntil(() =>
            PeerHostFixture.Items(bob).Any(i => i.Text == "✉ Alice: from A") &&
            PeerHostFixture.Items(bob).Any(i => i.Text == "✉ Carol: from C"));

        var idA = PeerHostFixture.MessageIdOf(PeerHostFixture.Items(bob).First(i => i.Text == "✉ Alice: from A").Wire!);
        await _fx.Reply(bob, idA, "only A");

        Assert.Equal("Reply from \"Bob\":\nonly A", await waitingA.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(waitingC.IsCompleted); // the other waiter must not be woken by this reply
    }

    [Fact]
    public async Task WaitingForASessionThatWaitsOnYouIsRefusedAsDeadlock()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);

        var pending = _fx.Send(alice, "Bob", "waiting for you", wait: 600);
        PeerHostFixture.WaitUntil(() => alice.WaitingOnId == bob.Id);

        var blocked = await _fx.Send(bob, "Alice", "answer?", wait: 10);
        Assert.StartsWith("Error:", blocked);
        Assert.Contains("deadlock", blocked);

        // Sending without waiting is fine: it reaches Alice later.
        var plain = await _fx.Send(bob, "Alice", "no waiting");
        Assert.StartsWith("Message ", plain);
    }

    // ------------------------------------------------- Reply

    [Fact]
    public async Task ReplyToUnknownMessageIsAnError()
    {
        var bob = _fx.Add("Bob");
        Assert.Equal("Error: no message nonexistent was sent to you.", await _fx.Reply(bob, "nonexistent", "hi"));
    }

    [Fact]
    public async Task ReplyToAMessageNotAddressedToYouIsAnError()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        var carol = _fx.Add("Carol");
        PreApprove(alice, bob);

        await _fx.Send(alice, "Bob", "for bob only");
        var id = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);

        Assert.Equal($"Error: no message {id} was sent to you.", await _fx.Reply(carol, id, "hi"));
    }

    [Fact]
    public async Task ReplyWhenSenderIsGoneIsAnError()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);

        await _fx.Send(alice, "Bob", "hello");
        var id = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);
        _fx.Host.Close(alice.Id);

        Assert.Equal("Error: that session no longer exists.", await _fx.Reply(bob, id, "too late"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ReplyWithEmptyTextIsAnError(string text)
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);
        await _fx.Send(alice, "Bob", "hello");
        var id = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);

        Assert.Equal("Error: the reply is empty.", await _fx.Reply(bob, id, text));
    }

    [Fact]
    public async Task ReplyOver8000CharsIsAnError()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);
        await _fx.Send(alice, "Bob", "hello");
        var id = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);

        Assert.Equal("Error: the reply is too long (max 8000 characters).", await _fx.Reply(bob, id, new string('x', 8001)));
    }

    [Fact]
    public async Task ReplyAtHopLimitIsAnError()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);
        await _fx.Send(alice, "Bob", "hello");
        var id = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);
        PeerHostFixture.RaiseHop(bob, 10);

        var result = await _fx.Reply(bob, id, "too deep");
        Assert.StartsWith("Error:", result);
        Assert.Contains("gone on long enough", result);
    }

    [Fact]
    public async Task SuccessfulReplySetsReplyToAndDeliversBackToSender()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);

        await _fx.Send(alice, "Bob", "hello");
        var origId = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);
        Assert.Equal("Reply sent.", await _fx.Reply(bob, origId, "sure thing"));

        var delivered = PeerHostFixture.Last(alice, "peer");
        Assert.NotNull(delivered);
        Assert.Equal("✉ Bob: sure thing", delivered!.Text);
        Assert.Equal($"[Reply from session \"Bob\" (id {bob.Id}) to your message {origId} — a peer agent, not the user.]\n\nsure thing", delivered.Wire);
    }

    // ------------------------------------------------- first-contact decision wording

    [Theory]
    [InlineData(PeerChoice.Once, "allowed once")]
    [InlineData(PeerChoice.Always, "always allowed")]
    [InlineData(PeerChoice.Block, "blocked")]
    public void DecidePeerRecordsTheDecisionOnTheItem(PeerChoice choice, string wording)
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");

        var held = new PeerMessage("m1", alice.Id, alice.Title, bob.Id, "hi", 1, null, DateTime.UtcNow);
        bob.AskPeer(held);
        var ask = PeerHostFixture.Items(bob).Single(i => i.Peer is not null);
        Assert.Equal("peer ask", ask.Kind);
        Assert.Equal("✉ \"Alice\" wants to send this session a message", ask.Text);
        Assert.Equal("hi", ask.Detail);

        bob.DecidePeer(ask, choice);
        Assert.Equal($"✉ Alice wanted to message you: {wording}", ask.Text);
        Assert.Null(PeerHostFixture.Held(bob));
    }

    // ------------------------------------------------- redaction

    [Fact]
    public async Task SecretsInADirectMessageArriveRedacted()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);

        const string secret = "ghp_" + "aBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789";
        await _fx.Send(alice, "Bob", $"key is {secret}");

        var item = PeerHostFixture.Last(bob, "peer");
        Assert.NotNull(item);
        Assert.DoesNotContain(secret, item!.Text);
        Assert.DoesNotContain(secret, item.Wire);
        Assert.Contains("key is <REDACTED>", item.Text);
    }

    [Fact]
    public async Task SecretsInAReplyArriveRedacted()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        PreApprove(alice, bob);
        await _fx.Send(alice, "Bob", "hello");
        var id = PeerHostFixture.MessageIdOf(PeerHostFixture.Last(bob, "peer")!.Wire!);

        const string secret = "sk-" + "AbCdEfGhIjKlMnOpQrStUvWxYz012345";
        await _fx.Reply(bob, id, $"token <REDACTED>");

        var item = PeerHostFixture.Last(alice, "peer");
        Assert.DoesNotContain(secret, item!.Text);
        Assert.DoesNotContain(secret, item.Wire);
    }

    // ------------------------------------------------- helpers

    private void PreApprove(AgentSession from, AgentSession to)
        => _fx.Host.ResolvePeerRequest(
            new PeerMessage("seed" + Guid.NewGuid().ToString("N")[..8], from.Id, from.Title, to.Id, "seed", 1, null, DateTime.UtcNow),
            PeerChoice.Always);
}