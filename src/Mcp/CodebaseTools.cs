using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RepoManager.Git;
using RepoManager.Indexing;
using RepoManager.Search;
using RepoManager.Storage;

namespace RepoManager.Mcp;

public sealed record SearchResponse(bool IndexUpToDate, string? Warning, string? Worktree, IReadOnlyList<SearchHit> Hits);

public sealed record SymbolResponse(bool IndexUpToDate, string? Warning, string? Worktree, IReadOnlyList<SymbolHit> Symbols);

/// <summary>
/// The agent-facing surface. Keep it small and composable: search -> read -> (agent decides).
///
/// Every tool first makes the index current for the worktree(s) it touches ("read your writes"): edits an agent
/// made a moment ago are searchable in the very next call, without the agent having to wait or poll.
/// </summary>
[McpServerToolType]
public sealed class CodebaseTools(
    SearchService search, SymbolService symbols, IndexStore store, WorktreeRegistry registry, IndexQueue queue, IndexSync sync, SessionScope scope)
{
    [McpServerTool(Name = "list_worktrees", ReadOnly = true)]
    [Description("Lists indexed worktrees (path, branch, HEAD, last indexed time, file count). A session scoped to one worktree only sees that one.")]
    public async Task<IReadOnlyList<WorktreeSummary>> ListWorktrees(CancellationToken ct)
    {
        var bound = await scope.GetBoundAsync(ct);
        var all = await store.ListWorktreesAsync(ct);
        return bound is null ? all : all.Where(w => PathUtil.Comparer.Equals(w.Path, bound.Info.Path)).ToList();
    }

    [McpServerTool(Name = "register_repository", Idempotent = true)]
    [Description("Call once per repository if search_code or find_symbol report that nothing is indexed. Idempotent.")]
    public async Task<object> RegisterRepository(
        [Description("Absolute path to a folder inside the repository, e.g. the output of `git rev-parse --show-toplevel`.")] string path,
        CancellationToken ct = default)
    {
        try
        {
            var repo = await sync.RegisterAsync(path, ct);
            return new
            {
                repository = repo.Name,
                commonDir = repo.CommonDir,
                worktrees = repo.Worktrees.Select(w => new { path = w.Info.Path, branch = w.Info.Branch, head = w.Info.HeadCommit, isMain = w.Info.IsMain }),
                warning = repo.Warning,
            };
        }
        catch (WorktreeRegistrationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "search_code", ReadOnly = true)]
    [Description("""
        Hybrid semantic + keyword search over the source code.
        Use this before grep, awk, sed, Glob or Read for any question about where code lives, how something works, or where a name is declared.
        Use natural language or identifiers.
        Prefer using it over grep/awk/sed for code questions.
        """)]
    public async Task<SearchResponse> SearchCode(
        [Description("Natural-language question or identifier to search for.")] string query,
        [Description("Only for sessions not bound to a worktree: worktree path or branch name. Omit = all worktrees.")] string? worktree = null,
        [Description("Optional repo-relative path prefix, e.g. 'src/Api/'.")] string? pathPrefix = null,
        [Description("Max results (1-50).")] int limit = 10,
        CancellationToken ct = default)
    {
        var (wt, _) = await scope.ResolveAsync(worktree, ct);

        // Unscoped + no argument = every worktree: bring them all up to date.
        var outcome = await sync.SyncAsync(wt is not null ? [wt] : registry.All, ct);
        var hits = await search.SearchAsync(query, wt?.Info.Path, pathPrefix, limit, ct);

        return new SearchResponse(outcome.UpToDate, outcome.Warning, wt?.Info.Path, hits);
    }

    [McpServerTool(Name = "find_symbol", ReadOnly = true)]
    [Description("""
        Finds where a type or member is declared (C# files; for other languages use search_code).
        Name can be simple ("RetryPolicy"), partly qualified ("Pipeline.Step3") or fully qualified ("Acme.Net.Pipeline.Step3").
        Prefer using it over grep/awk/sed for symbol questions.
        """)]
    public async Task<SymbolResponse> FindSymbol(
        [Description("Symbol name to look for (case-insensitive).")] string name,
        [Description("Optional kind filter: class, struct, interface, record, enum, delegate, method, constructor, property, field, event, indexer, operator.")] string? kind = null,
        [Description("Only for sessions not bound to a worktree: worktree path or branch name. Omit = all worktrees.")] string? worktree = null,
        [Description("Optional repo-relative path prefix, e.g. 'src/Billing.Api/'.")] string? pathPrefix = null,
        [Description("Max results (1-100).")] int limit = 20,
        CancellationToken ct = default)
    {
        var (wt, _) = await scope.ResolveAsync(worktree, ct);
        var outcome = await sync.SyncAsync(wt is not null ? [wt] : registry.All, ct);
        var found = await symbols.FindAsync(name, kind, wt?.Info.Path, pathPrefix, limit, ct);
        return new SymbolResponse(outcome.UpToDate, outcome.Warning, wt?.Info.Path, found);
    }

    [McpServerTool(Name = "index_status", ReadOnly = true)]
    [Description("Reports whether indexing work is pending (informational: search_code already waits for your worktree to be current).")]
    public async Task<object> IndexStatus(CancellationToken ct)
    {
        var bound = await scope.GetBoundAsync(ct);
        return new
        {
            pendingRequests = queue.PendingCount,
            worktrees = bound is null ? registry.All.Count : 1,
            worktree = bound?.Info.Path,
        };
    }

    // Ideas for next tools: diff_worktrees (path->blob diff between two worktrees is a single SQL query),
    // recent_changes (git log per path), find_references (needs a semantic model, i.e. MSBuildWorkspace).
}
