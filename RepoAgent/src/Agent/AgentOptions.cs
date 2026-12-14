namespace RepoAgent.Configuration;

public sealed class AgentOptions
{
    public ChatOptions Chat { get; set; } = new();
    /// <summary>JEV decision model (Lancet, Python subprocess). Empty ModelDirectory = off.</summary>
    public RepoAgent.Shared.Jev.JevOptions Jev { get; set; } = new();
}

public sealed class ChatOptions
{
    /// <summary>"OpenAI" (any OpenAI-compatible API) or "Ollama".</summary>
    public string Provider { get; set; } = "OpenAI";
    public string Endpoint { get; set; } = "https://api.runcrate.ai/v1";
    public string Model { get; set; } = "zai-org/GLM-5.3";
    /// <summary>Models offered by the Prompt tab's Model dropdown. An empty selection uses <see cref="Model"/>.</summary>
    public List<string> Models { get; set; } = [];
    /// <summary>Prefer user-secrets: Indexer:Chat:ApiKey.</summary>
    public string? ApiKey { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 600;
    /// <summary>A tool call that is silent (no result, no MCP progress notification) this long is abandoned and the agent is told. 0 = no limit. Overridable per tool.</summary>
    public int ToolIdleTimeoutSeconds { get; set; } = 120;
    /// <summary>Hard ceiling for one tool call, progress or not (a per-tool idle override above this raises it). 0 = no limit.</summary>
    public int ToolMaxTimeoutSeconds { get; set; } = 900;
    /// <summary>Model requests allowed per turn before the agent pauses and offers Continue. 0 = no limit.</summary>
    public int MaxModelRequestsPerTurn { get; set; } = 100;
    /// <summary>MCP tools are not sent as tool definitions: the agent finds them with ToolSearch (schemas arrive in the conversation) and runs them through CallTool.</summary>
    public bool DeferMcpTools { get; set; } = true;
    /// <summary>Context window of the chat model, for the usage bar in the UI.</summary>
    public int ContextWindowTokens { get; set; } = 1_000_000;
    /// <summary>When the history exceeds this many tokens, older turns are summarized into a recap and the recent ones kept. 0 = never compact.</summary>
    public int ContextTokenBudget { get; set; } = 100_000;
}
