namespace RepoManager.Git;

public sealed record WorktreeInfo(string Path, string? HeadCommit, string? Branch, bool IsMain, bool IsBare);

public sealed record RepositoryInfo(string CommonDir, string Name, IReadOnlyList<WorktreeInfo> Worktrees);

public sealed class WorktreeDiscovery(GitCli git)
{
    /// <summary>Given any path inside any worktree, find the shared git dir and all worktrees attached to it.</summary>
    public async Task<RepositoryInfo> DiscoverAsync(string anyWorktreePath, CancellationToken ct)
    {
        var commonDir = (await git.RunAsync(anyWorktreePath, ct, "rev-parse", "--path-format=absolute", "--git-common-dir")).Trim();
        commonDir = PathUtil.Normalize(commonDir);

        var porcelain = await git.RunAsync(anyWorktreePath, ct, "worktree", "list", "--porcelain");
        var worktrees = ParsePorcelain(porcelain);

        // Name the repo after the main worktree's folder (or the .git dir's parent for bare repos).
        var main = worktrees.FirstOrDefault(w => w.IsMain);
        var name = Path.GetFileName(main?.Path ?? Path.GetDirectoryName(commonDir)!);

        return new RepositoryInfo(commonDir, name, worktrees.Where(w => !w.IsBare).ToList());
    }

    internal static List<WorktreeInfo> ParsePorcelain(string porcelain)
    {
        var result = new List<WorktreeInfo>();
        string? path = null, head = null, branch = null;
        var bare = false;

        void Flush()
        {
            if (path is not null)
                result.Add(new WorktreeInfo(PathUtil.Normalize(path), head, branch, IsMain: result.Count == 0, bare));
            path = head = branch = null;
            bare = false;
        }

        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) { Flush(); continue; }

            if (line.StartsWith("worktree ", StringComparison.Ordinal)) path = line["worktree ".Length..];
            else if (line.StartsWith("HEAD ", StringComparison.Ordinal)) head = line["HEAD ".Length..];
            else if (line.StartsWith("branch ", StringComparison.Ordinal)) branch = line["branch ".Length..].Replace("refs/heads/", "");
            else if (line == "bare") bare = true;
            // "detached", "locked", "prunable" are ignored for now.
        }
        Flush();
        return result;
    }
}
