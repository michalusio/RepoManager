using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace RepoAgent.Agent;

/// <summary>
/// Deferred (MCP) tools: instead of putting every schema into the request's tool list, the agent gets three constant tools.
/// ToolSearch returns the schemas of matching tools as a normal tool result (so they sit in the conversation and the
/// provider's prompt cache is never invalidated); CallTool / CallToolAsk run a deferred tool by name. Ask-mode tools go
/// through CallToolAsk, which is wrapped for approval; the framework can only require approval per function, not per argument.
/// </summary>
public sealed class DeferredTools(IReadOnlyList<DeferredTools.Entry> entries)
{
    public sealed record Entry(string Name, string Description, AIFunction Function, bool Ask);

    private readonly Dictionary<string, Entry> _byName = entries.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    public bool Any => _byName.Count > 0;

    /// <summary>One line for the system prompt: the names the agent can look up.</summary>
    public string PromptNote => !Any ? "" :
        "Some tools are deferred: their definitions are not loaded. Call ToolSearch (query keywords, or \"select:name1,name2\") to get a tool's schema, " +
        "then run it with CallTool (or CallToolAsk when ToolSearch marks it as needing approval). Deferred tools: " +
        string.Join(", ", _byName.Values.Select(e => e.Name)) + ".";

    public IEnumerable<AITool> Tools()
    {
        if (!Any) yield break;
        yield return AIFunctionFactory.Create(ToolSearch, "ToolSearch",
            "Look up deferred tools. query: keywords, or \"select:name1,name2\" for exact names. Returns each tool's description and JSON schema, and which of CallTool / CallToolAsk runs it.");
        yield return AIFunctionFactory.Create((string name, Dictionary<string, JsonElement>? arguments, CancellationToken ct) => RunAsync(name, arguments, false, ct), "CallTool",
            "Run a deferred tool that ToolSearch marked as CallTool. name: tool name; arguments: object matching its schema.");
        yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create((string name, Dictionary<string, JsonElement>? arguments, CancellationToken ct) => RunAsync(name, arguments, true, ct), "CallToolAsk",
            "Run a deferred tool that ToolSearch marked as CallToolAsk (needs user approval). name: tool name; arguments: object matching its schema."));
    }

    private string ToolSearch(string query)
    {
        query = query.Trim();
        List<Entry> hits;
        if (query.StartsWith("select:", StringComparison.OrdinalIgnoreCase))
            hits = [.. query[7..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(n => _byName.GetValueOrDefault(n)).OfType<Entry>()];
        else
        {
            var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            hits = [.. _byName.Values
                .Select(e => (e, score: words.Count(w => e.Name.Contains(w, StringComparison.OrdinalIgnoreCase)) * 2
                                      + words.Count(w => e.Description.Contains(w, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.score > 0).OrderByDescending(x => x.score).Take(8).Select(x => x.e)];
        }
        if (hits.Count == 0) return "No matching deferred tools. Deferred tools: " + string.Join(", ", _byName.Values.Select(e => e.Name));
        var sb = new StringBuilder();
        foreach (var e in hits)
            sb.Append("## ").Append(e.Name).Append(e.Ask ? " (run with CallToolAsk)" : " (run with CallTool)").Append('\n')
              .Append(e.Description).Append("\nSchema: ").Append(e.Function.JsonSchema.GetRawText()).Append("\n\n");
        return sb.ToString().TrimEnd();
    }

    private async Task<object?> RunAsync(string name, Dictionary<string, JsonElement>? arguments, bool ask, CancellationToken ct)
    {
        if (!_byName.TryGetValue(name, out var e)) return $"Unknown deferred tool '{name}'. Use ToolSearch.";
        if (e.Ask != ask) return $"'{e.Name}' must be run with {(e.Ask ? "CallToolAsk" : "CallTool")}.";
        return await e.Function.InvokeAsync(new AIFunctionArguments(arguments?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value)), ct);
    }
}
