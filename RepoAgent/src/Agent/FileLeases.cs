using System.Diagnostics;

namespace RepoAgent.Agent;

/// <summary>
/// Exclusive per-file leases taken by Edit/Write. Held by a top-level session (its subagents share it) until its run ends,
/// its conversation is cleared or it is closed. The same file reached through another git worktree of the same repository
/// is a different file: it can be leased too, and the later agent is told who else changed it.
/// </summary>
public sealed class FileLeases
{
    private sealed record Lease(string OwnerId, string OwnerName, string Full, string? Repo, string? Rel);

    private static readonly StringComparer Cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly object _lock = new();
    private readonly Dictionary<string, Lease> _leases = new(Cmp);
    private readonly Dictionary<string, (string Top, string Common)?> _repoCache = new(Cmp);

    /// <summary>
    /// Takes (or keeps) the lease on <paramref name="full"/> for the owner. Atomic: of two concurrent callers exactly one gets it.
    /// Returns false with the holder's name when another agent holds it; otherwise <paramref name="note"/> may name agents that
    /// hold the same file in another worktree.
    /// </summary>
    public bool TryAcquire(string ownerId, string ownerName, string full, out string? heldBy, out string? note)
    {
        heldBy = note = null;
        var (repo, rel) = Locate(full); // runs git, so outside the lock
        lock (_lock)
        {
            if (_leases.TryGetValue(full, out var cur) && cur.OwnerId != ownerId) { heldBy = cur.OwnerName; return false; }
            _leases[full] = new Lease(ownerId, ownerName, full, repo, rel);
            if (repo is null) return true;
            var others = _leases.Values
                .Where(l => l.OwnerId != ownerId && l.Repo is not null && Cmp.Equals(l.Repo, repo) && Cmp.Equals(l.Rel, rel))
                .Select(l => l.OwnerName).Distinct().ToList();
            if (others.Count > 0)
                note = $"Note: {string.Join(", ", others.Select(n => $"\"{n}\""))} also modified this file in {(others.Count == 1 ? "their" : "their own")} worktree. Expect merge conflicts when the changes are combined.";
        }
        return true;
    }

    public void Release(string ownerId)
    {
        lock (_lock)
            foreach (var k in _leases.Where(p => p.Value.OwnerId == ownerId).Select(p => p.Key).ToList()) _leases.Remove(k);
    }

    // Repository identity (the shared .git directory) and the path inside the worktree; null when not in a git repo.
    private (string? Repo, string? Rel) Locate(string full)
    {
        var dir = Path.GetDirectoryName(full);
        while (dir is not null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        if (dir is null) return (null, null);
        (string Top, string Common)? info;
        lock (_lock) _repoCache.TryGetValue(dir, out info);
        if (info is null)
        {
            info = Git(dir);
            lock (_lock) _repoCache[dir] = info;
        }
        if (info is not { } i) return (null, null);
        return (i.Common, Path.GetRelativePath(i.Top, full).Replace('\\', '/'));
    }

    private static (string Top, string Common)? Git(string dir)
    {
        try
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "rev-parse", "--show-toplevel", "--git-common-dir" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(10_000)) { try { p.Kill(true); } catch { } return null; }
            if (p.ExitCode != 0) return null;
            var lines = stdout.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length < 2) return null;
            var common = Path.GetFullPath(lines[1], dir);
            return (Path.GetFullPath(lines[0]), Path.TrimEndingDirectorySeparator(common));
        }
        catch { return null; }
    }
}
