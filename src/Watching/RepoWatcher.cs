using Microsoft.Extensions.Options;
using RepoManager.Configuration;
using RepoManager.Git;
using RepoManager.Indexing;

namespace RepoManager.Watching;

/// <summary>
/// Turns file-system events into debounced <see cref="IndexRequest"/>s. Events are only *hints*: the indexer
/// always asks git for the real state, so dropped or spurious events are harmless (plus a periodic reconcile).
///
/// - One recursive watcher per worktree root  -> re-scan that worktree.
/// - One recursive watcher per common .git dir -> HEAD / index / refs / worktrees changes -> reconcile the repo
///   (catches commits, checkouts, `git worktree add/remove` for every worktree at once).
///
/// Caveat: FileSystemWatcher does not receive events for Windows folders bind-mounted into a Linux container,
/// so run this natively on the host (Postgres can stay in Docker).
/// </summary>
public sealed class RepoWatcher(
    WorktreeRegistry registry,
    IndexQueue queue,
    IOptions<IndexerOptions> options,
    ILogger<RepoWatcher> logger) : BackgroundService
{
    private readonly Lock _gate = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private TimeSpan Debounce => TimeSpan.FromMilliseconds(options.Value.DebounceMilliseconds);

    protected override Task ExecuteAsync(CancellationToken ct)
    {
        registry.Changed += Rebuild;
        Rebuild();
        ct.Register(() => { registry.Changed -= Rebuild; DisposeWatchers(); });
        return Task.CompletedTask;
    }

    private void Rebuild()
    {
        lock (_gate)
        {
            DisposeWatchers();
            var worktrees = registry.All;

            foreach (var wt in worktrees)
            {
                var w = Create(wt.Info.Path, e => OnWorktreeEvent(wt, e), () => queue.Enqueue(new IndexRequest(wt.RepoPath, null), Debounce));
                if (w is not null) _watchers.Add(w);
            }

            foreach (var repo in worktrees.GroupBy(w => w.CommonDir, PathUtil.Comparer))
            {
                var repoPath = repo.First().RepoPath;
                var w = Create(repo.Key, e => OnGitDirEvent(repoPath, repo.Key, e), () => queue.Enqueue(new IndexRequest(repoPath, null), Debounce));
                if (w is not null) _watchers.Add(w);
            }

            logger.LogInformation("Watching {Count} paths", _watchers.Count);
        }
    }

    private void OnWorktreeEvent(TrackedWorktree wt, FileSystemEventArgs e)
    {
        // Ignore anything inside a .git dir/file; the git-dir watcher handles those.
        var rel = PathUtil.ToRepoRelative(e.FullPath, wt.Info.Path);
        if (rel == ".git" || rel.StartsWith(".git/", StringComparison.Ordinal) || rel.Contains("/.git/", StringComparison.Ordinal)) return;

        // Cheap pre-filter for build/dependency output dirs (normally gitignored, but watchers fire on every
        // file in them, and each hint costs a `git ls-files` scan). Just a hint filter: the periodic reconcile
        // and the per-query sync still cover anything that would genuinely change the index.
        foreach (var seg in rel.Split('/'))
            if (seg.Equals("bin", StringComparison.OrdinalIgnoreCase) || seg.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || seg.Equals(".vs", StringComparison.OrdinalIgnoreCase))
                return;

        queue.Enqueue(new IndexRequest(wt.RepoPath, wt.Info.Path), Debounce);
    }

    private void OnGitDirEvent(string repoPath, string commonDir, FileSystemEventArgs e)
    {
        var rel = PathUtil.ToRepoRelative(e.FullPath, commonDir);
        var interesting = rel is "HEAD" or "index" or "packed-refs"
            || rel.StartsWith("refs/", StringComparison.Ordinal)
            || rel.StartsWith("worktrees/", StringComparison.Ordinal);
        if (interesting) queue.Enqueue(new IndexRequest(repoPath, null), Debounce);
    }

    private FileSystemWatcher? Create(string path, Action<FileSystemEventArgs> onEvent, Action onOverflow)
    {
        if (!Directory.Exists(path)) return null;
        try
        {
            var w = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Changed += (_, e) => onEvent(e);
            w.Created += (_, e) => onEvent(e);
            w.Deleted += (_, e) => onEvent(e);
            w.Renamed += (_, e) => onEvent(e);
            w.Error += (_, e) =>
            {
                logger.LogWarning(e.GetException(), "Watcher error on {Path}; scheduling full reconcile", path);
                onOverflow();
            };
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not watch {Path}", path);
            return null;
        }
    }

    private void DisposeWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }
}
