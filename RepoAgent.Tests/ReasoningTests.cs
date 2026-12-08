using Microsoft.Extensions.AI;
using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>
/// How the <see cref="AgentSession"/> run loop handles <see cref="TextReasoningContent"/>:
/// "thinking" chat items, bubble merging, ordering, and what goes back to the model.
/// </summary>
public class ReasoningTests
{
    [Fact]
    public void ReasoningBecomesThinkingChatItem()
    {
        using var h = new SessionHarness();
        h.Client.Enqueue(Updates.Reasoning("pondering the question"), Updates.Text("the answer"));
        var view = h.Send("question");

        var thinking = Assert.Single(view, i => i.Kind == "thinking");
        Assert.Equal("pondering the question", thinking.Text);
    }

    [Fact]
    public void EmptyOrNullReasoningIsSkipped()
    {
        using var h = new SessionHarness();
        h.Client.Enqueue(
            Updates.Reasoning(null),
            Updates.Reasoning(""),
            Updates.Text("the answer"));

        var view = h.Send("question");
        Assert.DoesNotContain(view, i => i.Kind == "thinking");
    }

    [Fact]
    public void ConsecutiveReasoningChunksMergeIntoOneBubble()
    {
        using var h = new SessionHarness();
        h.Client.Enqueue(
            Updates.Reasoning("step one. "),
            Updates.Reasoning("step two."),
            Updates.Text("the answer"));

        var view = h.Send("question");
        var thinking = Assert.Single(view, i => i.Kind == "thinking");
        Assert.Equal("step one. step two.", thinking.Text);
    }

    [Fact]
    public void TextDoesNotBreakTheThinkingBubble()
    {
        // Production's documented intent (AgentSession.cs: "one growing bubble per kind until a tool call /
        // queued message breaks the flow") is what the code does: a text chunk opens its own bubble but does
        // not stop the thinking bubble from growing. The test-plan wording ("text/tool-call breaks the flow")
        // was imprecise; this asserts the code's documented behavior.
        using var h = new SessionHarness();
        h.Client.Enqueue(
            Updates.Reasoning("first thought"),
            Updates.Text("hello"),
            Updates.Reasoning("second thought"));

        var view = h.Send("question");
        Assert.Equal(["first thoughtsecond thought"], view.Where(i => i.Kind == "thinking").Select(i => i.Text));
        Assert.Equal("hello", Assert.Single(view, i => i.Kind == "text").Text);
    }

    [Fact]
    public void ToolCallBreaksTheThinkingBubble()
    {
        using var h = new SessionHarness();
        h.Client.Enqueue(
            Updates.Reasoning("thinking about the tool"),
            Updates.Call("c1", "Read"),
            Updates.Reasoning("thinking again after the call"),
            Updates.Text("done"));

        var view = h.Send("question");
        Assert.Equal(["thinking about the tool", "thinking again after the call"],
            view.Where(i => i.Kind == "thinking").Select(i => i.Text));
    }

    [Fact]
    public void ReasoningTextToolCallOrderingIsPreserved()
    {
        using var h = new SessionHarness();
        h.Client.Enqueue(
            Updates.Reasoning("let me think"),
            Updates.Text("calling Read now"),
            Updates.Call("c1", "mcp__foo__Bar"));

        var view = h.Send("question");
        Assert.Equal(["thinking", "text", "tool call"],
            view.Where(i => i.Kind is "thinking" or "text" or "tool call").Select(i => i.Kind));
    }

    // Reasoning is kept in the history: the model sees its own thinking again on the next turn
    // (AgentSession no longer strips it, neither mid-run nor when restoring a saved session).
    [Fact]
    public void ReasoningIsResentToTheModelOnTheNextTurn()
    {
        using var h = new SessionHarness();
        h.Client.Enqueue(Updates.Reasoning("secret thought"), Updates.Text("the answer"));
        h.Send("first turn");

        Assert.Single(h.Client.Requests);
        h.Client.Enqueue(Updates.Text("second answer"));
        h.Send("second turn");
        Assert.Equal(2, h.Client.Requests.Count);

        // The second request's messages contain the first turn's reasoning, so the model can
        // continue from its own thinking.
        Assert.Contains(h.Client.Requests[1].Messages,
            m => m.Contents.Any(c => c is TextReasoningContent r && r.Text == "secret thought"));
    }
}