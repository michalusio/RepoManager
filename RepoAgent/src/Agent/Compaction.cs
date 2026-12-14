using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace RepoAgent.Agent;

/// <summary>
/// Context compaction: once a session's history outgrows <see cref="Configuration.ChatOptions.ContextTokenBudget"/>,
/// the oldest turns are condensed into one model-written recap (a GetResponseAsync call) and the history is replaced
/// with that recap plus the recent turns, which stay intact. Measured with the real tokenizer via <see cref="TokenCounter"/>.
/// </summary>
public static class Compaction
{
    private const int MaxResultChars = 2000;

    /// <summary>How large a recap to ask for, as a fraction of the tokens being summarized (within a floor and a ceiling).</summary>
    private const int MinRecapTokens = 200, MaxRecapTokens = 4000;

    /// <summary>
    /// The prompt for the summarizing model call; the transcript of the old turns is appended to it.
    /// Scales the recap to the summarized content (~7% of its tokens) instead of a fixed 150 words, and asks for a
    /// structured, bullet-per-turn recap so a large history is not crushed into one lossy paragraph.
    /// </summary>
    public static string PromptFor(int summarizedTokens) =>
        "Summarize this conversation so far for an AI assistant that is about to continue the same conversation " +
        "with only your summary and the most recent messages. Scale the recap to the content: one short bullet per " +
        $"meaningful turn or exchange, at most roughly {Math.Clamp(summarizedTokens / 15, MinRecapTokens, MaxRecapTokens)} tokens in total. " +
        "Structure it under these headings: 'Facts and decisions', 'Relevant files, directories and tools', 'Open questions'. " +
        "Keep every fact, decision, file path, tool name and open question later turns might rely on. Output only the summary.";

    /// <summary>Splits the history into (turns to summarize, recent turns to keep), or null when it fits or cannot be split.</summary>
    public static (List<ChatMessage> Old, List<ChatMessage> Kept)? Split(IList<ChatMessage> history, TokenCounter tokens, int budget)
    {
        if (budget <= 0 || history.Count == 0) return null;
        if (history.Sum(tokens.Count) <= budget) return null;

        // Keep the most recent messages, at least half the budget's worth...
        var end = history.Count;
        var sum = 0;
        do { end--; sum += tokens.Count(history[end]); }
        while (end > 0 && sum < budget / 2);

        // ...but only whole turns: the kept part starts where a user turn starts.
        while (end > 0 && history[end].Role != ChatRole.User) end--;
        if (end == 0) return null; // one turn already fills the budget; nothing older to summarize
        return ([.. history.Take(end)], [.. history.Skip(end)]);
    }

    /// <summary>A plain-text transcript of the old turns for the summarizing call, with large tool results truncated.</summary>
    public static string Transcript(IList<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            sb.Append(m.Role == ChatRole.User ? "User: " : m.Role == ChatRole.Assistant ? "Assistant: " : $"{m.Role}: ");
            var text = string.Join("\n", m.Contents.Select(Short));
            if (text.Length > MaxResultChars * 2) text = text[..MaxResultChars] + "\n[...truncated...]";
            sb.AppendLine(text);
        }
        return sb.ToString();
    }

    // Tool results dominate a long history but rarely matter word-for-word later; keep their head and tail.
    private static string Short(AIContent c)
    {
        if (c is not TextContent t) return c.ToString() ?? "";
        return t.Text.Length > MaxResultChars ? t.Text[..(MaxResultChars / 2)] + "\n[...truncated...]\n" + t.Text[^(MaxResultChars / 2)..] : t.Text;
    }
}
