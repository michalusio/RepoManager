using RepoIndexer.Indexing;

namespace RepoIndexer.Git;

/// <summary>
/// Produces { repo-relative path -> blob SHA } for the *working tree* of a worktree, i.e. including
/// uncommitted and untracked-but-not-ignored files. Cheap enough to run on every debounced change:
/// git reuses the index's stat cache, so only files that actually changed get re-hashed.
///
/// Files that must never be indexed (binary asset extensions, Git LFS-managed files) are dropped here, before
/// hashing: they don't appear in the snapshot at all, and nothing reads or hashes their content.
/// </summary>
public sealed class WorkingTreeSnapshotter(GitCli git, FileClassifier classifier, LfsDetector lfs)
{
    private const string SubmoduleMode = "160000";
    private const string SymlinkMode = "120000";

    public async Task<Dictionary<string, string>> CaptureAsync(string worktreePath, CancellationToken ct)
    {
        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        var needsHashing = new HashSet<string>(StringComparer.Ordinal);

        // 1. Everything in the index: "<mode> <sha> <stage>\t<path>"
        foreach (var entry in GitCli.SplitNul(await git.RunAsync(worktreePath, ct, "ls-files", "--stage", "-z")))
        {
            var tab = entry.IndexOf('\t');
            var meta = entry[..tab].Split(' ');
            var path = entry[(tab + 1)..];
            if (meta[0] is SubmoduleMode or SymlinkMode) continue;
            if (classifier.IsBinaryAsset(path)) continue;

            if (meta[2] == "0") snapshot[path] = meta[1];
            else needsHashing.Add(path); // merge conflict: index the working-tree content (with markers)
        }

        // 2. Deleted in the working tree.
        foreach (var path in GitCli.SplitNul(await git.RunAsync(worktreePath, ct, "ls-files", "--deleted", "-z")))
        {
            snapshot.Remove(path);
            needsHashing.Remove(path);
        }

        // 3. Modified + untracked (respecting .gitignore) -> hash current content.
        foreach (var path in GitCli.SplitNul(await git.RunAsync(worktreePath, ct, "ls-files", "--modified", "--others", "--exclude-standard", "-z")))
        {
            if (classifier.IsBinaryAsset(path)) continue;
            if (File.Exists(Path.Combine(worktreePath, path))) needsHashing.Add(path);
        }

        // 4. Git LFS: ask git which of the remaining files are LFS-managed and leave them out entirely.
        var candidates = new HashSet<string>(snapshot.Keys, StringComparer.Ordinal);
        candidates.UnionWith(needsHashing);
        foreach (var path in await lfs.FindAsync(worktreePath, candidates, ct))
        {
            snapshot.Remove(path);
            needsHashing.Remove(path);
        }

        if (needsHashing.Count > 0)
            foreach (var (path, sha) in await HashAsync(worktreePath, needsHashing.ToList(), ct))
                snapshot[path] = sha;

        return snapshot;
    }

    /// <summary>
    /// Hashes the given files with <c>git hash-object</c>, which applies the same clean filters (autocrlf...)
    /// as <c>git add</c> would, so SHAs line up with committed blobs in other worktrees.
    ///
    /// The worktree keeps changing while we scan: a file listed by <c>ls-files</c> a moment ago can be renamed,
    /// deleted or locked before git reads it, and a single unreadable path makes <c>--stdin-paths</c> fail the
    /// whole batch. So: try the batch; on failure retry it without the files that no longer exist; if that fails
    /// too, hash one by one. Whatever cannot be read is left out: a tracked file keeps its index SHA (already in
    /// the snapshot), anything else drops out until the next debounced change re-indexes it.
    /// </summary>
    private async Task<Dictionary<string, string>> HashAsync(string worktreePath, List<string> paths, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(paths.Count, StringComparer.Ordinal);

        if (await TryHashBatchAsync(worktreePath, paths, result, ct)) return result;

        // The batch failed: at least one path was unreadable. Drop the ones that are gone and try once more.
        var existing = paths.Where(p => File.Exists(Path.Combine(worktreePath, p))).ToList();
        if (await TryHashBatchAsync(worktreePath, existing, result, ct)) return result;

        // Still failing: a file vanished between the existence check and hashing. One process per file,
        // skipping whatever cannot be read (also covers paths containing '\n', which --stdin-paths cannot).
        foreach (var path in existing)
            try { result[path] = (await git.RunAsync(worktreePath, ct, "hash-object", "--", path)).Trim(); }
            catch (GitException) { }

        return result;
    }

    private async Task<bool> TryHashBatchAsync(string worktreePath, List<string> paths, Dictionary<string, string> result, CancellationToken ct)
    {
        if (paths.Count == 0) return true;

        string output;
        try { output = await git.RunAsync(worktreePath, string.Join('\n', paths) + "\n", ct, "hash-object", "--stdin-paths"); }
        catch (GitException) { return false; } // any partial output is discarded and re-hashed on retry

        var shas = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < paths.Count && i < shas.Length; i++) result[paths[i]] = shas[i];
        return true;
    }

    public async Task<string?> GetHeadAsync(string worktreePath, CancellationToken ct)
    {
        try { return (await git.RunAsync(worktreePath, ct, "rev-parse", "HEAD")).Trim(); }
        catch (GitException) { return null; } // empty repo
    }
}
