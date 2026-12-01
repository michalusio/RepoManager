using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Git;
using RepoIndexer.Storage;

namespace RepoIndexer.Indexing;

/// <summary>An agent asked for a repository we are not allowed to register on its own.</summary>
public sealed class WorktreeRegistrationException(string message) : Exception(message);

/// <summary>
/// The set of repositories to keep indexed: the ones listed in <c>Indexer:Repositories</c> plus the ones
/// registered on first use (<c>Indexer:AutoRegister</c>), which are remembered in the database across restarts.
///
/// Auto-registered repositories are identified by their common .git directory, not by a worktree path: worktrees
/// of agent runs come and go, the repository stays. If the repository itself disappears (a temp clone, say),
/// the worker calls <see cref="ForgetAsync"/> and its data is dropped.
/// </summary>
public sealed class RepositoryCatalog(IOptions<IndexerOptions> options, IndexStore store, ILogger<RepositoryCatalog> logger)
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _auto = new(PathUtil.Comparer);
    private readonly SemaphoreSlim _registration = new(1, 1);

    /// <summary>Paths to hand to repository reconciliation (a worktree path for configured repos, the common dir for auto ones).</summary>
    public IReadOnlyList<string> All
    {
        get { lock (_gate) return options.Value.Repositories.Concat(_auto).Distinct(PathUtil.Comparer).ToList(); }
    }

    public bool IsAutoRegistered(string repoPath)
    {
        lock (_gate) return _auto.Contains(repoPath);
    }

    /// <summary>Restores auto-registered repositories after a restart; drops the ones that no longer exist.</summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        foreach (var commonDir in await store.GetAutoRegisteredRepositoriesAsync(ct))
        {
            if (Directory.Exists(commonDir))
            {
                lock (_gate) _auto.Add(commonDir);
            }
            else
            {
                await store.DeleteRepositoryAsync(commonDir, ct);
                logger.LogInformation("Forgot auto-registered repository that no longer exists: {Path}", commonDir);
            }
        }

        int count;
        lock (_gate) count = _auto.Count;
        if (count > 0) logger.LogInformation("Restored {Count} auto-registered repositories", count);
    }

    /// <returns>The repo path to reconcile; null when auto-registration is disabled.</returns>
    /// <exception cref="WorktreeRegistrationException">The repository is outside <c>AutoRegister:AllowedRoots</c>.</exception>
    public async Task<string?> RegisterAsync(RepositoryInfo repo, CancellationToken ct)
    {
        var settings = options.Value.AutoRegister;
        if (!settings.Enabled) return null;

        if (settings.AllowedRoots.Count > 0 && !settings.AllowedRoots.Any(root => PathUtil.IsUnder(repo.CommonDir, root)))
        {
            throw new WorktreeRegistrationException(
                $"Repository '{repo.Name}' ({repo.CommonDir}) is outside Indexer:AutoRegister:AllowedRoots, so it is not registered " +
                "automatically. Add its folder to AllowedRoots or to Indexer:Repositories.");
        }

        await _registration.WaitAsync(ct); // two agents arriving at once for the same new repo register it once
        try
        {
            lock (_gate)
            {
                if (_auto.Contains(repo.CommonDir)) return repo.CommonDir;
            }

            await store.MarkAutoRegisteredAsync(repo.CommonDir, repo.Name, ct);
            lock (_gate) _auto.Add(repo.CommonDir);
            logger.LogInformation("Auto-registered repository {Name} ({Path})", repo.Name, repo.CommonDir);
            return repo.CommonDir;
        }
        finally
        {
            _registration.Release();
        }
    }

    public async Task ForgetAsync(string repoPath, CancellationToken ct)
    {
        lock (_gate) _auto.Remove(repoPath);
        await store.DeleteRepositoryAsync(repoPath, ct);
    }
}
