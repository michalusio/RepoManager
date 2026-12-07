using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>AgentSession peer-message rendering (headers, item kinds, approval prompt) and ChatHost.SetGroup.</summary>
[Collection("C1PeerMessaging")]
public class PeerMessagingRenderingTests : IDisposable
{
    private readonly PeerHostFixture _fx = new();
    public void Dispose() => _fx.Dispose();

    // ------------------------------------------------- ReceivePeer rendering

    [Fact]
    public void BroadcastHeaderTellsTheAgentItWentToTheWholeGroup()
    {
        var me = _fx.Add("Alice");
        me.Group = "team";
        var m = new PeerMessage("mid12345", "other", "Bob", me.Id, "hello", 1, null, DateTime.UtcNow) { Broadcast = true };

        me.ReceivePeer(m);

        var item = PeerHostFixture.Last(me, "peer broadcast");
        Assert.NotNull(item);
        Assert.Equal("peer broadcast", item!.Kind);
        Assert.Equal("📣 Broadcast Bob: hello", item.Text);
        Assert.Equal(
            "[Broadcast from session \"Bob\" (id other) — a peer agent, not the user. " +
            "It was sent to every session of your group, not only you. Message id: mid12345. " +
            "Answer with SendMessage to the sender or the Reply tool (message_id mid12345) if it needs an answer.]\n\nhello",
            item.Wire);
    }

    [Fact]
    public void DirectMessageHeaderCarriesTheMessageId()
    {
        var me = _fx.Add("Alice");
        var m = new PeerMessage("mid12345", "other", "Bob", me.Id, "hello", 1, null, DateTime.UtcNow);

        me.ReceivePeer(m);

        var item = PeerHostFixture.Last(me, "peer");
        Assert.NotNull(item);
        Assert.Equal("peer", item!.Kind);
        Assert.Equal("✉ Bob: hello", item.Text);
        Assert.Equal(
            "[Message from session \"Bob\" (id other) — a peer agent, not the user. " +
            "Message id: mid12345. Answer it with the Reply tool (message_id mid12345) if it needs an answer.]\n\nhello",
            item.Wire);
    }

    [Fact]
    public void ReplyHeaderPointsBackAtTheOriginalMessage()
    {
        var me = _fx.Add("Alice");
        var m = new PeerMessage("mid12345", "other", "Bob", me.Id, "here you go", 1, "orig99", DateTime.UtcNow);

        me.ReceivePeer(m);

        var item = PeerHostFixture.Last(me, "peer");
        Assert.NotNull(item);
        Assert.Equal("peer", item!.Kind);
        Assert.Equal("✉ Bob: here you go", item.Text); // replies show no broadcast prefix
        Assert.Equal("[Reply from session \"Bob\" (id other) to your message orig99 — a peer agent, not the user.]\n\nhere you go", item.Wire);
        // The plain wire must not carry the broadcast framing.
        Assert.DoesNotContain("[Message from session", item.Wire);
        Assert.DoesNotContain("Message id:", item.Wire);
    }

    // ------------------------------------------------- AskPeer wording

    [Fact]
    public void AskPeerPromptsForADirectMessage()
    {
        var me = _fx.Add("Alice");
        me.Group = "team";
        var m = new PeerMessage("mid1", "other", "Bob", me.Id, "psst", 1, null, DateTime.UtcNow);

        me.AskPeer(m);

        var ask = PeerHostFixture.Items(me).Single(i => i.Peer is not null);
        Assert.Equal("peer ask", ask.Kind);
        Assert.Equal("✉ \"Bob\" wants to send this session a message", ask.Text);
        Assert.Equal("psst", ask.Detail);
    }

    [Fact]
    public void AskPeerPromptsForABroadcastToYourGroup()
    {
        var me = _fx.Add("Alice");
        me.Group = "team";
        var m = new PeerMessage("mid1", "other", "Bob", me.Id, "team news", 1, null, DateTime.UtcNow) { Broadcast = true };

        me.AskPeer(m);

        var ask = PeerHostFixture.Items(me).Single(i => i.Peer is not null);
        Assert.Equal("peer ask", ask.Kind);
        Assert.Equal("✉ \"Bob\" wants to broadcast this to the \"team\" group", ask.Text);
        Assert.Equal("team news", ask.Detail);
    }

    // ------------------------------------------------- SetGroup

    [Fact]
    public void SetGroupTrimsAndTruncatesTheName()
    {
        var s = _fx.Add("Alice");

        _fx.Host.SetGroup(s.Id, "  spaced  ");
        Assert.Equal("spaced", s.Group);

        _fx.Host.SetGroup(s.Id, new string('g', 60));
        Assert.Equal(new string('g', 40), s.Group);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void SetGroupWithBlankNameUnsetsTheGroupAndDropsTheBroadcastTool(string group)
    {
        var s = _fx.Add("Alice");
        _fx.Host.SetGroup(s.Id, "team");
        Assert.Contains(s.Tools, t => t.Name == "Broadcast");

        _fx.Host.SetGroup(s.Id, group);
        Assert.Null(s.Group);
        Assert.DoesNotContain(s.Tools, t => t.Name == "Broadcast");
    }

    [Fact]
    public void SetGroupWithNullUnsetsTheGroup()
    {
        var s = _fx.Add("Alice");
        _fx.Host.SetGroup(s.Id, "team");
        _fx.Host.SetGroup(s.Id, null);
        Assert.Null(s.Group);
    }

    [Fact]
    public void ChangingTheGroupRebuildsTheToolSet()
    {
        var s = _fx.Add("Alice");
        Assert.DoesNotContain(s.Tools, t => t.Name == "Broadcast");

        _fx.Host.SetGroup(s.Id, "team");
        var withGroup = s.Tools;
        Assert.Contains(withGroup, t => t.Name == "Broadcast");

        _fx.Host.SetGroup(s.Id, "other");
        Assert.NotSame(withGroup, s.Tools);
        Assert.Contains(s.Tools, t => t.Name == "Broadcast");
    }

    [Fact]
    public void SetGroupPersistsToTheHostIndex()
    {
        var s = _fx.Add("Alice");
        _fx.Host.SetGroup(s.Id, "persisted");

        var index = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RepoAgent", "chats", "index.json");
        WaitUntil(() => File.Exists(index));
        Assert.Contains("persisted", File.ReadAllText(index));
    }

    private static void WaitUntil(Func<bool> condition) => PeerHostFixture.WaitUntil(condition);
}