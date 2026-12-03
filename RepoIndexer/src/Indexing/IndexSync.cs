using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Git;

namespace RepoIndexer.Indexing;

/// <param name="UpToDate">True when the index reflects the working tree as of the call.</param>
/// <param name="Warning">Human/agent-readable explanation when <paramref name="UpToDate"/> is false.</param>
public sealed record SyncOutcome(bool UpToDate, string? Warning)
{
    public static SyncOutcome Ok { get; } = new(true, null);
}

/// <param name="Warning">Set when indexing did not finish within the wait; the worktrees are then still being indexed.</param>
public sealed record RegisteredRepository(string Name, string CommonDir, IReadOnlyList<TrackedWorktree> Worktrees, string? Warning);

/// <summary>
/// Entry point for "I'm working in this worktree": resolves it (registering its repository on first use) and
/// implements the read-your-writes gate used by MCP tools: before answering, force an immediate re-scan of the
/// worktree and wait for it, so edits an agent made a moment ago are already searchable.
/// </summary>
public sealed class IndexSync(
    IndexQueue queue,
    WorktreeRegistry registry,
    WorktreeDiscovery discovery,
    RepositoryCatalog catalog,
    IOptions<IndexerOptions> options,
    ILogger<IndexSync> logger)
{
    private TimeSpan DefaultTimeout => TimeSpan.FromSeconds(Math.Max(1, options.Value.QueryFreshnessTimeoutSeconds));

    /// <summary>
    /// Resolves a worktree path (or any folder inside it) or a branch name. Unknown paths that lie inside a git
    /// repository are registered on the spot (if <c>Indexer:AutoRegister</c> allows it) and the call returns once the
    /// repository's worktrees are known; indexing their files then happens as part of the first query.
    /// </summary>
    /// <exception cref="WorktreeRegistrationException">The repository is not allowed to be auto-registered.</exception>
    public async Task<TrackedWorktree?> ResolveAsync(string spec, CancellationToken ct, TimeSpan? timeout = null)
    {
        var found = registry.Find(spec);
        if (found is not null) return found;

        var directory = ExistingDirectory(spec);
        if (directory is not null && await TryDiscoverAsync(directory, ct) is { } repo)
        {
            // Known repository (worktree created moments ago) -> just re-discover it; unknown -> register it.
            var known = registry.All.FirstOrDefault(w => PathUtil.Comparer.Equals(w.CommonDir, repo.CommonDir));
            var repoPath = known?.RepoPath ?? await catalog.RegisterAsync(repo, ct);
            if (repoPath is null) return null; // auto-registration disabled

            await WaitAllAsync([new IndexRequest(repoPath, null)], timeout, ct);
            return registry.Find(spec);
        }

        // A branch name, or a path outside any repository: re-discover everything we know once, then give up.
        await WaitAllAsync(catalog.All.Select(r => new IndexRequest(r, null)), timeout, ct);
        return registry.Find(spec);
    }

    /// <summary>
    /// Explicitly registers the repository that contains <paramref name="path"/> (any folder inside it) and waits until
    /// its worktrees are indexed. Idempotent: an already known repository is just re-scanned.
    /// </summary>
    /// <exception cref="WorktreeRegistrationException">Not an existing git repository, outside AllowedRoots, or auto-registration disabled.</exception>
    public async Task<RegisteredRepository> RegisterAsync(string path, CancellationToken ct, TimeSpan? timeout = null)
    {
        var directory = ExistingDirectory(path)
            ?? throw new WorktreeRegistrationException($"'{path}' is not an existing folder.");
        var repo = await TryDiscoverAsync(directory, ct)
            ?? throw new WorktreeRegistrationException($"'{path}' is not inside a git repository.");

        var known = registry.All.FirstOrDefault(w => PathUtil.Comparer.Equals(w.CommonDir, repo.CommonDir));
        var repoPath = known?.RepoPath ?? await catalog.RegisterAsync(repo, ct)
            ?? throw new WorktreeRegistrationException("Repository auto-registration is disabled (Indexer:AutoRegister:Enabled).");

        var warning = await WaitAllAsync([new IndexRequest(repoPath, null)], timeout, ct);
        var worktrees = registry.All.Where(w => PathUtil.Comparer.Equals(w.CommonDir, repo.CommonDir)).ToList();
        return new RegisteredRepository(repo.Name, repo.CommonDir, worktrees, warning);
    }

    public Task<SyncOutcome> SyncAsync(TrackedWorktree worktree, CancellationToken ct) => SyncAsync([worktree], ct);

    public async Task<SyncOutcome> SyncAsync(IEnumerable<TrackedWorktree> worktrees, CancellationToken ct, TimeSpan? timeout = null)
    {
        var requests = worktrees.Select(w => new IndexRequest(w.RepoPath, w.Info.Path)).Distinct().ToList();
        return await WaitAllAsync(requests, timeout, ct) is { } failure
            ? new SyncOutcome(false, failure)
            : SyncOutcome.Ok;
    }

    private static string? ExistingDirectory(string spec)
    {
        try
        {
            var path = PathUtil.Normalize(spec);
            if (Directory.Exists(path)) return path;
            if (File.Exists(path)) return Path.GetDirectoryName(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return null;
    }

    private async Task<RepositoryInfo?> TryDiscoverAsync(string directory, CancellationToken ct)
    {
        try { return await discovery.DiscoverAsync(directory, ct); }
        catch (GitException) { return null; } // not a git repository (or git refuses it, e.g. unsafe ownership)
    }

    /// <returns>null on success, otherwise a warning message.</returns>
    private async Task<string?> WaitAllAsync(IEnumerable<IndexRequest> requests, TimeSpan? timeoutOverride, CancellationToken ct)
    {
        var timeout = timeoutOverride ?? DefaultTimeout;
        var tasks = requests.Select(queue.EnqueueAndWait).ToList();
        if (tasks.Count == 0) return null;

        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout, ct);
            return null;
        }
        catch (TimeoutException)
        {
            return $"Indexing did not finish within {timeout.TotalSeconds:0}s (large initial index?). Results may not include very recent changes; retry shortly.";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "Indexer is shutting down; results may be stale.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Freshness sync failed");
            return $"Indexing failed ({ex.Message}); results may be stale.";
        }
    }
}
