using Microsoft.Extensions.AI;
using RepoAgent.Agent;
using RepoAgent.Configuration;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>Context compaction: history over ContextTokenBudget is summarized into a recap; recent turns stay intact.</summary>
public class CompactionTests
{
    private static TokenCounter Tokens() => new(noTokenizer: true); // estimate only (~4 chars/token), deterministic in tests

    // ------------------------------------------------- Split

    [Fact]
    public void SplitReturnsNullWhenHistoryFits()
    {
        var history = new List<ChatMessage> { new(ChatRole.User, "hello"), new(ChatRole.Assistant, "hi") };
        Assert.Null(Compaction.Split(history, Tokens(), budget: 1000));
    }

    [Fact]
    public void SplitReturnsNullWithoutBudget()
    {
        var history = new List<ChatMessage> { new(ChatRole.User, "hello") };
        Assert.Null(Compaction.Split(history, Tokens(), budget: 0));
    }

    [Fact]
    public void SplitKeepsRecentWholeTurnsAndSummarizesTheRest()
    {
        // 3 turns of ~20 tokens each (estimate: 4 chars/token).
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, new string('a', 80)),
            new(ChatRole.Assistant, new string('b', 80)),
            new(ChatRole.User, new string('c', 80)),
            new(ChatRole.Assistant, new string('d', 80)),
            new(ChatRole.User, new string('e', 80)),
            new(ChatRole.Assistant, new string('f', 80)),
        };
        var split = Compaction.Split(history, Tokens(), budget: 100);
        Assert.NotNull(split);
        Assert.Equal(2, split.Value.Old.Count);                    // the first turn
        Assert.StartsWith("aaaa", split.Value.Old[0].Text);
        Assert.Equal(4, split.Value.Kept.Count);                    // the last two turns stay whole
        Assert.Equal("cccc", split.Value.Kept[0].Text[..4]);
        Assert.Equal(ChatRole.User, split.Value.Kept[0].Role);      // the kept part starts at a user turn
    }

    [Fact]
    public void SplitReturnsNullWhenOneTurnExceedsTheBudget()
    {
        var history = new List<ChatMessage> { new(ChatRole.User, new string('x', 400)) };
        Assert.Null(Compaction.Split(history, Tokens(), budget: 50));
    }

    // ------------------------------------------------- Transcript

    [Fact]
    public void TranscriptTruncatesLargeToolResults()
    {
        var big = new string('x', 2500);
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, new List<AIContent>
        {
            new TextContent("look"),
            new TextContent(big),
        }) };
        var transcript = Compaction.Transcript(messages);
        Assert.Contains("[...truncated...]", transcript);
        Assert.DoesNotContain(new string('x', 2000), transcript);
    }

    // ------------------------------------------------- mid-run guard (Checkpoint)

    [Fact]
    public void LongToolLoopGetsBudgetWarningBeforeTheNextModelRequest()
    {
        using var fx = new SessionHarness(chat => chat.ContextTokenBudget = 100, withToolLoop: true);
        fx.Fx.WriteFile("big.txt", new string('x', 400));
        // One turn with a tool loop: a Read whose result (~100 tokens) pushes the history over the
        // budget, then one more model request, which must already carry the system note.
        fx.Client.Enqueue(Updates.Call("c1", "Read", new Dictionary<string, object?> { ["path"] = "big.txt" }), Updates.Text("done"));
        fx.Send("read the file");

        var snap = fx.Session.Snapshot();
        // The tool loop was stopped gracefully after the over-budget tool result: the run asked to Continue.
        Assert.True(snap.LimitHit);
        Assert.Contains(snap.View, v => v.Kind == "error" && v.Text.Contains("Press Continue"));
        Assert.Contains(snap.View, v => v.Kind == "compacted" && v.Text.Contains("mid-turn"));
        Assert.Contains(snap.History[^1].Text, "big.txt"); // the history is intact, ready for the next run
    }

    [Fact]
    public void ShortToolLoopDoesNotGetBudgetWarning()
    {
        using var fx = new SessionHarness(withToolLoop: true);
        fx.Fx.WriteFile("small.txt", "hi");
        fx.Client.Enqueue(Updates.Call("c1", "Read", new Dictionary<string, object?> { ["path"] = "small.txt" }), Updates.Text("done"));
        fx.Send("read the file");

        var snap = fx.Session.Snapshot();
        Assert.False(snap.LimitHit); // a small loop stays under the budget and runs to completion
        Assert.DoesNotContain(snap.View, v => v.Kind == "compacted" && v.Text.Contains("mid-turn"));
    }

    // ------------------------------------------------- end to end (session run)

    [Fact]
    public void LongHistoryIsCompactedBetweenTurns()
    {
        using var fx = new SessionHarness(chat => chat.ContextTokenBudget = 100);
        // Turn 1: fills the budget (400 chars ~ 100 tokens). A plain answer, no tool call.
        fx.Client.Enqueue(Updates.Text("ok one"));
        fx.Send(new string('a', 400));

        // Turn 2: pushes the history over. Compaction runs first (non-streaming), then the turn.
        fx.Client.EnqueueResponse("The user greeted twice; the assistant acknowledged.");
        fx.Client.Enqueue(Updates.Text("ok two"));
        fx.Send(new string('b', 400));

        var snap = fx.Session.Snapshot();

        // The model's history now starts with the recap and holds the second turn intact.
        Assert.StartsWith("[System note:", snap.History[0].Text);
        Assert.Contains("The user greeted twice", snap.History[0].Text);
        Assert.Contains("ok two", snap.History[^1].Text);
        Assert.Equal(ChatRole.User, snap.History[1].Role);
        Assert.Equal(new string('b', 400), snap.History[1].Text);

        // The compaction call carried the summarization prompt plus the old-turn transcript.
        var compactionCall = Assert.Single(fx.Client.Requests, r => r.Messages[^1].Text.StartsWith(Compaction.PromptFor(0)[..20]));
        Assert.StartsWith(Compaction.PromptFor(0)[..20], compactionCall.Messages[^1].Text);
        Assert.Contains("aaaa", compactionCall.Messages[^1].Text);

        // The tab shows what happened; the original view is not rewritten.
        Assert.Contains(snap.View, v => v.Kind == "compacted");
    }

    [Fact]
    public void ShortHistoryIsNotCompacted()
    {
        using var fx = new SessionHarness(chat => chat.ContextTokenBudget = 100);
        fx.Client.Enqueue(Updates.Text("hi"));
        fx.Send("hello");
        var snap = fx.Session.Snapshot();
        Assert.DoesNotContain(snap.View, v => v.Kind == "compacted");
        Assert.Equal(2, snap.History.Count);
    }

    [Fact]
    public void CompactionFailureLeavesHistoryIntact()
    {
        using var fx = new SessionHarness(chat => chat.ContextTokenBudget = 100);
        fx.Client.Enqueue(Updates.Text("ok one"));
        fx.Send(new string('a', 400));
        // No EnqueueResponse: the compaction call throws.
        fx.Client.Enqueue(Updates.Text("ok two"));
        fx.Send(new string('b', 400));

        var snap = fx.Session.Snapshot();
        Assert.Contains(snap.View, v => v.Kind == "error" && v.Text.Contains("Compacting"));
        Assert.Equal(new string('a', 400), snap.History[0].Text); // nothing lost
        Assert.Contains("ok two", snap.History[^1].Text);
    }
}
