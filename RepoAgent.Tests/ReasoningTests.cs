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

    // Documented intent (ChatTab: "reasoning is not sent back to the model", and the test plan) is asserted
    // below. Fixed: the run folds its updates into the history with reasoning stripped (NoReasoning in
    // AgentSession), both mid-run and when restoring a saved session.
    [Fact]
    public void ReasoningIsNotResentToTheModelOnTheNextTurn()
    {
        using var h = new SessionHarness();
        h.Client.Enqueue(Updates.Reasoning("secret thought"), Updates.Text("the answer"));
        h.Send("first turn");

        Assert.Single(h.Client.Requests);
        h.Client.Enqueue(Updates.Text("second answer"));
        h.Send("second turn");
        Assert.Equal(2, h.Client.Requests.Count);

        // Dump of the model requests (the mock's replies were: [Reasoning "secret thought", Text "the answer"]
        // on turn 1 and [Text "second answer"] on turn 2).
        foreach (var (req, i) in h.Client.Requests.Select((r, i) => (r, i)))
        {
            Console.WriteLine($"--- model request {i + 1} ---");
            foreach (var m in req.Messages)
            {
                var kinds = string.Join("+", m.Contents.Select(c => c.GetType().Name));
                Console.WriteLine($"[{m.Role}] Text={System.Text.Json.JsonSerializer.Serialize(m.Text)} Contents: {kinds}");
            }
        }

        foreach (var request in h.Client.Requests)
            foreach (var message in request.Messages)
                Assert.DoesNotContain(message.Contents, c => c is TextReasoningContent);
    }
}