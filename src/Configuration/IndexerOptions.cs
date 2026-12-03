namespace RepoManager.Configuration;

public sealed class IndexerOptions
{
    /// <summary>Paths to repositories to monitor. Any worktree path works; all sibling worktrees are discovered.</summary>
    public List<string> Repositories { get; set; } = [];

    /// <summary>
    /// Repositories an agent points us at (via ?worktree=...) are registered on first use and remembered.
    /// </summary>
    public AutoRegisterOptions AutoRegister { get; set; } = new();

    /// <summary>Quiet period after the last file-system event before a worktree is re-scanned.</summary>
    public int DebounceMilliseconds { get; set; } = 1500;

    /// <summary>Full reconcile of every repo on a timer, as a safety net for dropped watcher events.</summary>
    public int ReconcileIntervalMinutes { get; set; } = 10;

    /// <summary>
    /// How long an MCP query waits for the worktree to be re-indexed before answering anyway (with a warning).
    /// The wait is usually well under a second; it only gets long during a big first-time index.
    /// </summary>
    public int QueryFreshnessTimeoutSeconds { get; set; } = 30;

    public long MaxFileBytes { get; set; } = 512 * 1024;

    /// <summary>File names / extensions never sent to the embedding model.</summary>
    public List<string> SensitivePatterns { get; set; } =
        [".env", ".env.*", "*.pem", "*.key", "*.pfx", "*.p12", "id_rsa", "id_ed25519", "*.kdbx", "secrets.json", "appsettings.*.local.json"];

    /// <summary>
    /// Binary assets: never hashed, read, embedded or listed. Matched on the file name (or the whole path if the
    /// pattern contains '/'). A real binary would be caught by content sniffing anyway, but only after being read,
    /// and some formats (ASCII .fbx) are text and would otherwise be embedded.
    /// Note: values from appsettings are ADDED to these defaults, not substituted for them.
    /// </summary>
    public List<string> BinaryPatterns { get; set; } =
        ["*.png", "*.jpg", "*.jpeg", "*.fbx", "*.blend", "*.dds", "*.ttf", "*.otf"];

    /// <summary>
    /// Leave out files git considers managed by Git LFS (<c>filter=lfs</c> in .gitattributes), plus LFS pointer files
    /// found by content. They are not hashed or read, so the LFS clean filter never runs on behalf of the indexer.
    /// </summary>
    public bool SkipGitLfs { get; set; } = true;

    /// <summary>Paths that are tracked but not worth indexing (lock files, generated code, vendored deps...).</summary>
    public List<string> ExcludePatterns { get; set; } =
        ["*.lock", "package-lock.json", "*.min.js", "*.min.css", "*.map", "*.svg", "*.Designer.cs", "*.g.cs", "*.g.i.cs"];

    public ChunkingOptions Chunking { get; set; } = new();
    public EmbeddingOptions Embedding { get; set; } = new();
    public ChatOptions Chat { get; set; } = new();
}

public sealed class ChatOptions
{
    /// <summary>"OpenAI" (any OpenAI-compatible API) or "Ollama".</summary>
    public string Provider { get; set; } = "OpenAI";
    public string Endpoint { get; set; } = "https://api.runcrate.ai/v1";
    public string Model { get; set; } = "zai-org/GLM-5.3";
    /// <summary>Prefer user-secrets: Indexer:Chat:ApiKey.</summary>
    public string? ApiKey { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 600;
    /// <summary>A tool call that is silent (no result, no MCP progress notification) this long is abandoned and the agent is told. 0 = no limit. Overridable per tool.</summary>
    public int ToolIdleTimeoutSeconds { get; set; } = 120;
    /// <summary>Hard ceiling for one tool call, progress or not (a per-tool idle override above this raises it). 0 = no limit.</summary>
    public int ToolMaxTimeoutSeconds { get; set; } = 900;
    /// <summary>Model requests allowed per turn before the agent pauses and offers Continue. 0 = no limit.</summary>
    public int MaxModelRequestsPerTurn { get; set; } = 100;
    /// <summary>Context window of the chat model, for the usage bar in the UI.</summary>
    public int ContextWindowTokens { get; set; } = 1_000_000;
}

public sealed class ChunkingOptions
{
    public int MaxLines { get; set; } = 60;
    public int OverlapLines { get; set; } = 10;
    public int MaxChars { get; set; } = 1200;
}

public sealed class EmbeddingOptions
{
    /// <summary>"Ollama" (local server), "OpenAI" (any OpenAI-compatible API: OpenAI, hosted gateways, vLLM...) or "Hashing" (offline dev mode, not semantic).</summary>
    public string Provider { get; set; } = "Ollama";

    /// <summary>Ollama: the server root (e.g. http://localhost:11434). OpenAI-compatible: the API root ending in /v1 (e.g. https://api.runcrate.ai/v1); "embeddings" is appended.</summary>
    public string Endpoint { get; set; } = "http://localhost:11434";

    public string Model { get; set; } = "snowflake-arctic-embed:33m";

    /// <summary>
    /// API key for hosted OpenAI-compatible providers, sent as a Bearer token. Prefer user-secrets
    /// (`dotnet user-secrets set Indexer:Embedding:ApiKey &lt;key&gt;`) or the Indexer__Embedding__ApiKey
    /// environment variable over appsettings.json.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Must match the vectors that end up in the database. Ollama: the model's native output size.
    /// OpenAI-compatible: sent as the API's "dimensions" parameter (MRL truncation) — e.g. 1024 for
    /// Qwen/Qwen3-Embedding-8B, whose native 4096 exceeds the 2000 dimensions pgvector's HNSW index
    /// supports. Changing it clears the index and re-builds it on startup.
    /// </summary>
    public int Dimensions { get; set; } = 384;
    /// <summary>
    /// Texts per embedding request. Chunks of SEVERAL files are combined into one request (not one request per file),
    /// so a repository of tiny files is not 5000 single-text round trips. On CPU the server processes a batch serially,
    /// so a bigger batch is not faster, only fewer round trips; it is also a longer wait per request (see RequestTimeoutSeconds).
    /// </summary>
    public int BatchSize { get; set; } = 32;

    /// <summary>
    /// How many embedding requests may be in flight at once. Keep 1 unless the Ollama server has spare compute (a GPU)
    /// AND runs with OLLAMA_NUM_PARALLEL >= this value. Measured on a 4-core CPU: 1 vs 4 slots, 1 vs 4 concurrent
    /// requests: identical throughput, because the work is compute-bound.
    /// </summary>
    public int Concurrency { get; set; } = 1;

    /// <summary>
    /// Sent as keep_alive with every Ollama request: how long the model stays loaded after the last use (Ollama's own
    /// default is 5 minutes). A duration like "24h"; for "forever" use "-1m".
    /// </summary>
    public string KeepAlive { get; set; } = "24h";

    /// <summary>Per-request timeout. A batch of large chunks on a CPU can take over a minute.</summary>
    public int RequestTimeoutSeconds { get; set; } = 600;
}

public sealed class AutoRegisterOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// If not empty, only repositories located under one of these folders are registered automatically
    /// (the check uses the repository's .git directory, so worktrees elsewhere on disk of an allowed repository are fine).
    /// Empty = any git repository on this machine. Strongly recommended to set: whoever can reach the loopback port
    /// can otherwise make this process index any repository the user account can read.
    /// </summary>
    public List<string> AllowedRoots { get; set; } = [];
}
