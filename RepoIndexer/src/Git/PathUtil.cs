namespace RepoIndexer.Git;

public static class PathUtil
{
    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Absolute, OS-native separators, no trailing separator. Git prints "C:/x/y" on Windows.</summary>
    public static string Normalize(string path)
    {
        // Git Bash / MSYS style drive paths ("/c/Users/me") are not valid Windows paths. (Other MSYS mounts such as
        // "/tmp" can't be mapped; clients should pass `git rev-parse --show-toplevel`, which is always native.)
        if (OperatingSystem.IsWindows() && path.Length >= 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && (path.Length == 2 || path[2] == '/'))
            path = $"{path[1]}:{(path.Length > 2 ? path[2..] : "/")}";

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static bool IsUnder(string candidate, string root)
    {
        var c = Normalize(candidate);
        var r = Normalize(root);
        return c.Equals(r, Comparison) || c.StartsWith(r + Path.DirectorySeparatorChar, Comparison);
    }

    /// <summary>Repo-relative path in git form (forward slashes).</summary>
    public static string ToRepoRelative(string fullPath, string worktreeRoot) =>
        Path.GetRelativePath(worktreeRoot, fullPath).Replace('\\', '/');
}
