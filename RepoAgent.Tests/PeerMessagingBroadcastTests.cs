using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>Broadcast: tool presence, error paths, group fan-out, first-contact approval, redaction.</summary>
[Collection("C1PeerMessaging")]
public class PeerMessagingBroadcastTests : IDisposable
{
    private readonly PeerHostFixture _fx = new();
    public void Dispose() => _fx.Dispose();

    // ------------------------------------------------- tool presence

    [Fact]
    public void SessionFunctionsIncludeBroadcastOnlyWhileGroupIsSet()
    {
        var me = _fx.Add("Alice");
        Assert.DoesNotContain("Broadcast", _fx.Tools(me).Keys);

        me.Group = "team";
        Assert.Contains("Broadcast", _fx.Tools(me).Keys);

        me.Group = null;
        Assert.DoesNotContain("Broadcast", _fx.Tools(me).Keys);
    }

    [Fact]
    public void SessionToolsIncludeBroadcastOnlyWhileGroupIsSet()
    {
        var me = _fx.Add("Alice");
        Assert.DoesNotContain(me.Tools, t => t.Name == "Broadcast");

        me.Group = "team";
        Assert.Contains(me.Tools, t => t.Name == "Broadcast");
    }

    [Fact]
    public void ForSessionSkipsSpecWhenFunctionIsAbsent()
    {
        var me = _fx.Add("Alice");
        var tools = BuiltInTools.ForSession(_fx.Tools(me));
        Assert.Equal(new[] { "Subagent", "ListSessions", "SendMessage", "Reply", "Plan" }, tools.Select(t => t.Name).ToArray());
    }

    // ------------------------------------------------- error paths

    [Fact]
    public void BroadcastWithoutGroupTellsTheAgentToAskTheUser()
    {
        var me = _fx.Add("Alice");
        var result = _fx.BroadcastRaw(me, "hello");
        Assert.StartsWith("Error:", result);
        Assert.Contains("no group", result);
        Assert.Contains("Ask the user", result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public async Task BroadcastOfEmptyTextIsAnError(string text)
    {
        var me = _fx.Add("Alice");
        me.Group = "team";
        Assert.Equal("Error: the message is empty.", await _fx.Broadcast(me, text));
    }

    [Fact]
    public async Task BroadcastOver8000CharsIsAnError()
    {
        var me = _fx.Add("Alice");
        me.Group = "team";
        var result = await _fx.Broadcast(me, new string('x', 8001));
        Assert.Equal("Error: the message is too long (max 8000 characters).", result);
    }

    [Fact]
    public async Task BroadcastAtHopLimitSaysTheConversationHasGoneOnLongEnough()
    {
        var me = _fx.Add("Alice");
        me.Group = "team";
        var other = _fx.Add("Bob");
        other.Group = "team";

        PeerHostFixture.RaiseHop(me, 10); // the next message would be 11
        var result = await _fx.Broadcast(me, "ping");
        Assert.StartsWith("Error:", result);
        Assert.Contains("gone on long enough", result);
    }

    [Fact]
    public async Task BroadcastWithNoOtherGroupMemberIsAnError()
    {
        var me = _fx.Add("Alice");
        me.Group = "solo";
        var outsider = _fx.Add("Bob");
        outsider.Group = "other-team";

        var result = await _fx.Broadcast(me, "hello");
        Assert.StartsWith("Error:", result);
        Assert.Contains("no other session is in group \"solo\"", result);
    }

    // ------------------------------------------------- delivery

    [Fact]
    public async Task BroadcastReachesEveryOtherGroupMemberOnly()
    {
        var me = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        var carol = _fx.Add("Carol");
        var dave = _fx.Add("Dave");
        me.Group = bob.Group = carol.Group = "team";
        dave.Group = "elsewhere";

        // Grant Bob and Carol permission beforehand so the broadcast is delivered, not held.
        _fx.Host.ResolvePeerRequest(
            new PeerMessage("seed1", me.Id, me.Title, bob.Id, "seed", 1, null, DateTime.UtcNow), PeerChoice.Always);
        _fx.Host.ResolvePeerRequest(
            new PeerMessage("seed2", me.Id, me.Title, carol.Id, "seed", 1, null, DateTime.UtcNow), PeerChoice.Always);

        var result = await _fx.Broadcast(me, "hello team");

        Assert.Contains("delivered to 2 session(s)", result);
        Assert.Contains("\"Bob\"", result);
        Assert.Contains("\"Carol\"", result);
        Assert.Contains("group \"team\"", result);

        foreach (var target in new[] { bob, carol })
        {
            var item = PeerHostFixture.Last(target, "peer broadcast");
            Assert.NotNull(item);
            Assert.Equal("📣 Broadcast Alice: hello team", item!.Text);
            Assert.Contains($"[Broadcast from session \"Alice\" (id {me.Id})", item.Wire);
            Assert.Contains("sent to every session of your group", item.Wire);
            Assert.Contains("Message id:", item.Wire);
            Assert.StartsWith("[Broadcast from session", item.Wire);
            Assert.Null(PeerHostFixture.Held(target)); // delivered immediately, nothing held
        }
        Assert.Empty(PeerHostFixture.Items(me));
        Assert.Empty(PeerHostFixture.Items(dave));
    }

    [Fact]
    public async Task BroadcastFirstContactIsHeldPerRecipient()
    {
        var me = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        var carol = _fx.Add("Carol");
        me.Group = bob.Group = carol.Group = "team";

        // Bob already approved the sender; Carol has not.
        _fx.Host.ResolvePeerRequest(
            new PeerMessage("seed", me.Id, me.Title, bob.Id, "seed", 1, null, DateTime.UtcNow), PeerChoice.Always);

        var result = await _fx.Broadcast(me, "hello team");

        Assert.Contains("\"Bob\"", result);
        Assert.Contains("the user must approve first contact before it reaches \"Carol\"", result);

        // Bob got it immediately.
        Assert.NotNull(PeerHostFixture.Last(bob, "peer broadcast"));
        Assert.Null(PeerHostFixture.Held(bob));

        // Carol is held: nothing before the user decides.
        var held = PeerHostFixture.Held(carol);
        Assert.NotNull(held);
        Assert.True(held!.Broadcast);
        Assert.Equal(me.Id, held.FromId);
        Assert.Null(PeerHostFixture.Last(carol, "peer broadcast"));

        // The user approves: the message arrives now.
        _fx.Host.ResolvePeerRequest(held, PeerChoice.Once);
        var item = PeerHostFixture.Last(carol, "peer broadcast");
        Assert.NotNull(item);
        Assert.StartsWith("📣 Broadcast Alice: hello team", item!.Text);
    }

    [Fact]
    public async Task BroadcastBlockedByUserNeverArrives()
    {
        var me = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        me.Group = bob.Group = "team";

        var result = await _fx.Broadcast(me, "hello");
        Assert.Contains("the user must approve first contact before it reaches \"Bob\"", result);

        var held = PeerHostFixture.Held(bob);
        Assert.NotNull(held);
        _fx.Host.ResolvePeerRequest(held!, PeerChoice.Block);
        Assert.Null(PeerHostFixture.Last(bob, "peer broadcast"));
        Assert.Empty(PeerHostFixture.Items(me));
    }

    [Fact]
    public async Task EachBroadcastCarriesAFreshId()
    {
        var me = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        me.Group = bob.Group = "team";
        _fx.Host.ResolvePeerRequest(
            new PeerMessage("seed", me.Id, me.Title, bob.Id, "seed", 1, null, DateTime.UtcNow), PeerChoice.Always);

        await _fx.Broadcast(me, "one");
        await _fx.Broadcast(me, "two");

        var items = PeerHostFixture.Items(bob).Where(i => i.Kind == "peer broadcast").ToList();
        Assert.Equal(2, items.Count);
        Assert.NotEqual(PeerHostFixture.MessageIdOf(items[0].Wire!), PeerHostFixture.MessageIdOf(items[1].Wire!));
    }

    // ------------------------------------------------- redaction

    [Fact]
    public async Task SecretsInABroadcastArriveRedacted()
    {
        var me = _fx.Add("Alice");
        var bob = _fx.Add("Bob");
        me.Group = bob.Group = "team";
        _fx.Host.ResolvePeerRequest(
            new PeerMessage("seed", me.Id, me.Title, bob.Id, "seed", 1, null, DateTime.UtcNow), PeerChoice.Always);

        const string secret = "ghp_" + "aBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789";
        await _fx.Broadcast(me, $"key is {secret}, keep it safe");

        var item = PeerHostFixture.Last(bob, "peer broadcast");
        Assert.NotNull(item);
        Assert.DoesNotContain(secret, item!.Text);
        Assert.DoesNotContain(secret, item.Wire);
        Assert.Contains(RedactingAIFunction.Marker, item.Text);
        Assert.Contains("key is <REDACTED>, keep it safe", item.Text);
    }
}