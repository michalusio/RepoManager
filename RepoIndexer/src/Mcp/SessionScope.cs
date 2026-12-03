using ModelContextProtocol;
using RepoIndexer.Indexing;

namespace RepoIndexer.Mcp;

/// <summary>
/// Which worktree an MCP client is working in. Declared by the client in the MCP URL, once per worktree:
///
///     http://127.0.0.1:5199/mcp?worktree=C:/src/myrepo-feature      (any folder inside it works, e.g. the cwd)
///     http://127.0.0.1:5199/mcp?worktree=feature-branch             (or a unique branch name)
///
/// (or the same value in an <c>X-Worktree</c> header). A scoped session can only see and read its own worktree:
/// other worktrees' uncommitted work never shows up in its results. An unscoped session may query all worktrees.
///
/// This is a guard against accidental cross-talk between agents, NOT a security boundary: the server listens on
/// loopback only and any local client can claim any worktree.
/// </summary>
public sealed class SessionScope(IHttpContextAccessor http, IndexSync sync)
{
    private string? Declared
    {
        get
        {
            var ctx = http.HttpContext;
            if (ctx is null) return null;
            var value = ctx.Request.Query["worktree"].FirstOrDefault() ?? ctx.Request.Headers["X-Worktree"].FirstOrDefault();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    private async Task<TrackedWorktree?> ResolveSpecAsync(string spec, CancellationToken ct)
    {
        try { return await sync.ResolveAsync(spec, ct); }
        catch (WorktreeRegistrationException ex) { throw new McpException(ex.Message); }
    }

    /// <summary>The worktree this session is bound to, or null for an unscoped session.</summary>
    public async Task<TrackedWorktree?> GetBoundAsync(CancellationToken ct)
    {
        var declared = Declared;
        if (declared is null) return null;
        return await ResolveSpecAsync(declared, ct)
            ?? throw new McpException($"This session is scoped to '{declared}', which is not a known worktree or branch, and could not be registered " +
                                      "(it must be an existing folder inside a git repository, with Indexer:AutoRegister enabled).");
    }

    /// <summary>
    /// The worktree a tool call acts on: the bound one (an explicit argument may only repeat it), else the explicit
    /// argument, else null (= all worktrees, for tools where that makes sense).
    /// </summary>
    public async Task<(TrackedWorktree? Worktree, bool Bound)> ResolveAsync(string? explicitWorktree, CancellationToken ct)
    {
        var bound = await GetBoundAsync(ct);

        if (bound is not null)
        {
            if (explicitWorktree is not null)
            {
                var requested = await ResolveSpecAsync(explicitWorktree, ct);
                if (requested?.Id != bound.Id)
                    throw new McpException($"This session is scoped to worktree '{bound.Info.Path}' ({bound.Info.Branch ?? "detached"}); other worktrees are not accessible.");
            }
            return (bound, true);
        }

        if (explicitWorktree is null) return (null, false);

        var wt = await ResolveSpecAsync(explicitWorktree, ct)
            ?? throw new McpException($"Unknown worktree or branch '{explicitWorktree}'. Use list_worktrees.");
        return (wt, false);
    }
}
