using System.Collections.Concurrent;
using RepoManager.Git;

namespace RepoManager.Indexing;

public sealed record TrackedWorktree(int Id, string RepoPath, string CommonDir, WorktreeInfo Info);

/// <summary>In-memory view of known worktrees, shared by the indexer (writer), watcher and MCP tools (readers).</summary>
public sealed class WorktreeRegistry
{
    private readonly ConcurrentDictionary<string, TrackedWorktree> _byPath = new(PathUtil.Comparer);

    /// <summary>Raised when the set of worktrees of a repository changes (added / removed).</summary>
    public event Action? Changed;

    public IReadOnlyCollection<TrackedWorktree> All => _byPath.Values.ToList();

    public void ReplaceRepository(string commonDir, IReadOnlyList<TrackedWorktree> worktrees)
    {
        var before = _byPath.Values.Where(w => PathUtil.Comparer.Equals(w.CommonDir, commonDir)).Select(w => w.Info.Path).ToHashSet(PathUtil.Comparer);
        foreach (var stale in before.Except(worktrees.Select(w => w.Info.Path), PathUtil.Comparer)) _byPath.TryRemove(stale, out _);
        foreach (var wt in worktrees) _byPath[wt.Info.Path] = wt;

        if (!before.SetEquals(worktrees.Select(w => w.Info.Path))) Changed?.Invoke();
    }

    /// <summary>Resolve by worktree path or branch name — agents usually think in branches.</summary>
    public TrackedWorktree? Resolve(string pathOrBranch)
    {
        if (_byPath.TryGetValue(SafeNormalize(pathOrBranch), out var byPath)) return byPath;
        var byBranch = _byPath.Values.Where(w => string.Equals(w.Info.Branch, pathOrBranch, StringComparison.Ordinal)).ToList();
        return byBranch.Count == 1 ? byBranch[0] : null;
    }

    /// <summary>Exact worktree path, unique branch name, or any folder/file inside a worktree (e.g. an agent's cwd).</summary>
    public TrackedWorktree? Find(string spec)
    {
        var exact = Resolve(spec);
        if (exact is not null) return exact;
        try { return FindContaining(PathUtil.Normalize(spec)); }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    public TrackedWorktree? FindContaining(string fullPath) =>
        _byPath.Values.Where(w => PathUtil.IsUnder(fullPath, w.Info.Path)).MaxBy(w => w.Info.Path.Length);

    private static string SafeNormalize(string p)
    {
        try { return PathUtil.Normalize(p); } catch { return p; }
    }
}
