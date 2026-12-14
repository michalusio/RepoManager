using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Npgsql;
using OllamaSharp;
using Pgvector.Npgsql;
using RepoIndexer.Configuration;
using RepoIndexer.Git;
using RepoIndexer.Infrastructure;
using RepoIndexer.Indexing;
using RepoIndexer.Mcp;
using RepoIndexer.Search;
using RepoIndexer.Storage;
using RepoIndexer.Watching;

var builder = WebApplication.CreateBuilder(args);
// User secrets are only added automatically in Development; this tool runs as Production by default.
// Added last, so secrets override appsettings.json (and, unlike in Development, also env vars and the command line).
builder.Configuration.AddUserSecrets<Program>(optional: true, reloadOnChange: false);

builder.Services.Configure<IndexerOptions>(builder.Configuration.GetSection("Indexer"));
builder.Services.Configure<InfrastructureOptions>(builder.Configuration.GetSection("Infrastructure"));
builder.Services.AddSingleton<DockerComposeBootstrapper>();
builder.Services.AddSingleton<EmbeddingModelBootstrapper>();

// --- Storage -------------------------------------------------------------------------------------------
builder.Services.AddSingleton(_ =>
{
    var connectionString = builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
    var dsb = new NpgsqlDataSourceBuilder(connectionString);
    dsb.UseVector();
    return dsb.Build();
});
builder.Services.AddSingleton<SchemaInitializer>();
builder.Services.AddSingleton<IndexStore>();

// --- Embeddings ----------------------------------------------------------------------------------------
// Any IEmbeddingGenerator works (Microsoft.Extensions.AI): Ollama locally, or OpenAI / Azure / Voyage etc.
builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
{
    var o = sp.GetRequiredService<IOptions<IndexerOptions>>().Value.Embedding;
    return o.Provider switch
    {
        "Ollama" => new OllamaEmbeddingGenerator(o),
        "OpenAI" => new OpenAIEmbeddingGenerator(o), // any OpenAI-compatible API: OpenAI, hosted gateways, vLLM...
        "Hashing" => new HashingEmbeddingGenerator(o.Dimensions), // offline dev/test only, not semantic
        _ => throw new NotSupportedException($"Embedding provider '{o.Provider}' is not wired up yet."),
    };
});

// --- Git + indexing pipeline ---------------------------------------------------------------------------
builder.Services.AddSingleton<GitCli>();
builder.Services.AddSingleton<WorktreeDiscovery>();
builder.Services.AddSingleton<LfsDetector>();
builder.Services.AddSingleton<WorkingTreeSnapshotter>();
builder.Services.AddSingleton<FileClassifier>();
builder.Services.AddSingleton<LineWindowChunker>();
builder.Services.AddSingleton<RoslynCSharpChunker>();
builder.Services.AddSingleton<MarkdownChunker>();
builder.Services.AddSingleton<SymbolExtractor>();
builder.Services.AddSingleton<IChunker, CompositeChunker>();
builder.Services.AddSingleton<IndexQueue>();
builder.Services.AddSingleton<IndexSync>();
builder.Services.AddSingleton<WorktreeRegistry>();
builder.Services.AddSingleton<RepositoryCatalog>();
builder.Services.AddHostedService<IndexingWorker>();
builder.Services.AddHostedService<RepoWatcher>();

// --- Query side: MCP server over Streamable HTTP --------------------------------------------------------
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<SessionScope>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddSingleton<SymbolService>();
builder.Services
    .AddMcpServer(options =>
    {
        // Sent to MCP clients in the initialize response; agents see it as the server's description.
        options.ServerInstructions = """
        Provides utilities for searching through code with semantic search and symbol search.
        You can ask questions about the codebase, and it will find relevant code snippets or symbols that match your query.
        Prefer using it over grep/glob/awk/sed for code questions.
        """;
    })
    .WithHttpTransport()
    .WithTools<CodebaseTools>();

var app = builder.Build();

// --- Loopback hardening: Host check (DNS-rebinding) + shared bearer token (cross-origin) -----------------
// A web page can send requests to 127.0.0.1 but (unlike a DNS-rebindable domain) cannot read responses without
// the token; a rebound domain fails the Host check. /health stays open for `docker compose --wait`-style probes.
var loopbackToken = LoopbackAuth.GetOrCreateToken();
app.Use(async (ctx, next) =>
{
    if (!LoopbackAuth.IsLoopbackHost(ctx.Request.Host.Host))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!ctx.Request.Path.StartsWithSegments("/health") && !LoopbackAuth.HasValidToken(
            ctx.Request.Headers.Authorization.FirstOrDefault(), loopbackToken))
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next();
});

// Startup order matters: services up -> embedding model present -> schema.
var stopping = app.Lifetime.ApplicationStopping;
await app.Services.GetRequiredService<DockerComposeBootstrapper>().EnsureAsync(stopping);
await app.Services.GetRequiredService<EmbeddingModelBootstrapper>().EnsureAsync(stopping);
await app.Services.GetRequiredService<SchemaInitializer>().EnsureAsync(stopping);
await app.Services.GetRequiredService<RepositoryCatalog>().LoadAsync(stopping);

app.MapMcp("/mcp");
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// Warm-up for launch scripts: registers the worktree's repository if needed, indexes the worktree and returns
// when it is searchable, so the agent's first tool call doesn't pay for it.
//   curl -fsS -X POST -H "Authorization: Bearer $(cat "$LOCALAPPDATA/RepoManager/loopback-token.txt")" \
//     "http://127.0.0.1:5199/sync?worktree=<path>&timeout=300"
app.MapPost("/sync", async (string worktree, int? timeout, IndexSync sync, CancellationToken ct) =>
{
    var limit = timeout is null ? (TimeSpan?)null : TimeSpan.FromSeconds(Math.Clamp(timeout.Value, 1, 3600));
    try
    {
        var wt = await sync.ResolveAsync(worktree, ct, limit);
        if (wt is null)
            return Results.NotFound(new { error = $"'{worktree}' is not a known worktree and could not be registered (existing folder inside a git repository, Indexer:AutoRegister enabled)." });

        var outcome = await sync.SyncAsync([wt], ct, limit);
        return Results.Ok(new { worktree = wt.Info.Path, branch = wt.Info.Branch, upToDate = outcome.UpToDate, warning = outcome.Warning });
    }
    catch (WorktreeRegistrationException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
    }
});

app.Run();
