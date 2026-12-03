using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using RepoManager.Configuration;

namespace RepoManager.Git;

/// <summary>
/// Finds the files git considers managed by Git LFS (<c>filter=lfs</c> attribute), so the indexer can leave them
/// alone BEFORE anything touches their content:
/// - the working copy of an LFS file is either a huge binary (smudged) or a 130-byte pointer: useless either way;
/// - hashing a modified LFS file with <c>git hash-object</c> runs the LFS clean filter, which reads the whole file
///   and copies it into <c>.git/lfs/objects</c>: not something a background indexer should do on every re-scan.
///
/// Git itself answers the question (<c>git check-attr</c>), so nested .gitattributes files, precedence, negation and
/// info/attributes all behave exactly as for git. Answers are cached per worktree and re-queried only for new paths,
/// or entirely when any .gitattributes file (or info/attributes) changed. A repository without any attributes file
/// costs nothing. Global attribute files (core.attributesFile) are not considered.
/// </summary>
public sealed class LfsDetector(GitCli git, IOptions<IndexerOptions> options)
{
    private sealed class State
    {
        public string Fingerprint = "";
        public string? InfoAttributes;
        public bool InfoAttributesResolved;
        public readonly Dictionary<string, bool> Known = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, State> _states = new(PathUtil.Comparer);

    /// <returns>The subset of <paramref name="candidates"/> (repo-relative, forward slashes) that is LFS-managed.</returns>
    public async Task<HashSet<string>> FindAsync(string worktreePath, IReadOnlyCollection<string> candidates, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!options.Value.SkipGitLfs || candidates.Count == 0) return result;

        var state = _states.GetOrAdd(worktreePath, _ => new State());
        if (!state.InfoAttributesResolved)
        {
            state.InfoAttributes = await ResolveInfoAttributesAsync(worktreePath, ct);
            state.InfoAttributesResolved = true;
        }

        var fingerprint = Fingerprint(worktreePath, candidates, state.InfoAttributes);
        if (fingerprint != state.Fingerprint)
        {
            state.Known.Clear(); // attributes changed: every earlier answer may be wrong
            state.Fingerprint = fingerprint;
        }
        if (fingerprint.Length == 0) return result; // no attributes file anywhere -> nothing can be LFS

        var unknown = candidates.Where(p => !state.Known.ContainsKey(p)).ToList();
        if (unknown.Count > 0)
        {
            var lfs = await QueryAsync(worktreePath, unknown, ct);
            foreach (var path in unknown) state.Known[path] = lfs.Contains(path);
        }

        foreach (var path in candidates)
            if (state.Known[path]) result.Add(path);

        if (state.Known.Count > candidates.Count + 1000) // forget deleted files
        {
            var live = candidates as ISet<string> ?? candidates.ToHashSet(StringComparer.Ordinal);
            foreach (var stale in state.Known.Keys.Where(k => !live.Contains(k)).ToList()) state.Known.Remove(stale);
        }
        return result;
    }

    private async Task<HashSet<string>> QueryAsync(string worktreePath, List<string> paths, CancellationToken ct)
    {
        // `check-attr -z --stdin`: NUL-terminated paths in, NUL-terminated (path, attribute, value) triples out.
        var input = string.Concat(paths.Select(p => p + '\0'));
        var output = GitCli.SplitNul(await git.RunAsync(worktreePath, input, ct, "check-attr", "-z", "--stdin", "filter"));

        var lfs = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 2 < output.Length; i += 3)
            if (output[i + 1] == "filter" && output[i + 2] == "lfs") lfs.Add(output[i]);
        return lfs;
    }

    /// <summary>Stat-based, so no hashing is needed to notice an edited (even uncommitted) .gitattributes.</summary>
    private static string Fingerprint(string worktreePath, IReadOnlyCollection<string> candidates, string? infoAttributes)
    {
        var parts = new List<string>();

        foreach (var path in candidates)
        {
            if (path != ".gitattributes" && !path.EndsWith("/.gitattributes", StringComparison.Ordinal)) continue;
            var info = new FileInfo(Path.Combine(worktreePath, path));
            if (info.Exists) parts.Add($"{path}:{info.LastWriteTimeUtc.Ticks}:{info.Length}");
        }

        if (infoAttributes is not null)
        {
            var info = new FileInfo(infoAttributes);
            if (info.Exists) parts.Add($"info:{info.LastWriteTimeUtc.Ticks}:{info.Length}");
        }

        parts.Sort(StringComparer.Ordinal);
        return string.Join('|', parts);
    }

    private async Task<string?> ResolveInfoAttributesAsync(string worktreePath, CancellationToken ct)
    {
        try { return (await git.RunAsync(worktreePath, ct, "rev-parse", "--path-format=absolute", "--git-path", "info/attributes")).Trim(); }
        catch (GitException) { return null; }
    }
}
