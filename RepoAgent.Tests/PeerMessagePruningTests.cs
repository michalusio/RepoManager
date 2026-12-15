using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>Pruning of the peer-message store: old entries go away, recent ones stay replayable for Reply().</summary>
[Collection("C1PeerMessaging")]
public class PeerMessagePruningTests : IDisposable
{
    private readonly PeerHostFixture _fx = new();
    public void Dispose() => _fx.Dispose();

    private void Store(PeerMessage m) =>
        typeof(ChatHost).GetMethod("Store", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(_fx.Host, [m]);

    [Fact]
    public async Task RecentMessageStaysReplayable()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        var send = await _fx.Send(alice, bob.Title, "hello");
        var id = PeerHostFixture.SentId(send);

        var reply = await _fx.Reply(bob, id, "hi back");

        Assert.Equal("Reply sent.", reply);
    }

    [Fact]
    public async Task PruneDropsMessagesOlderThanTheCutoffAndKeepsRecentOnes()
    {
        var alice = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        // 300 stale messages: past the prune threshold, all older than the retention window.
        var old = DateTime.UtcNow - TimeSpan.FromHours(25);
        for (var i = 0; i < 300; i++)
            Store(new PeerMessage($"old{i:x4}", alice.Id, alice.Title, bob.Id, "stale", 1, null, old));

        var send = await _fx.Send(alice, bob.Title, "fresh"); // triggers a prune in Store()
        var freshId = PeerHostFixture.SentId(send);

        // The stale messages were delivered; Reply must refuse them (pruned), but the fresh one still works.
        var replyOld = await _fx.Reply(bob, "old0000", "late");
        Assert.Equal("Error: no message old0000 was sent to you.", replyOld);

        var replyFresh = await _fx.Reply(bob, freshId, "here");
        Assert.Equal("Reply sent.", replyFresh);
    }
}
