using System.Reflection;
using RepoIndexer.Git;
using Xunit;

namespace RepoIndexer.Tests.Git;

public class WorktreeDiscoveryParsePorcelainTests
{
    private const string Single = "worktree /tmp/repo\nHEAD abc123\nbranch refs/heads/main\n\n";

    // ParsePorcelain is internal; invoke it by reflection (no production change).
    private static List<WorktreeInfo> ParsePorcelain(string porcelain) =>
        (List<WorktreeInfo>)typeof(WorktreeDiscovery)
            .GetMethod("ParsePorcelain", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!
            .Invoke(null, [porcelain])!;

    [Fact]
    public void SingleWorktreeIsParsed()
    {
        var worktrees = ParsePorcelain(Single);

        var w = Assert.Single(worktrees);
        Assert.Equal("abc123", w.HeadCommit);
        Assert.Equal("main", w.Branch);
        Assert.True(w.IsMain);
        Assert.False(w.IsBare);
    }

    [Fact]
    public void MultipleWorktreesAreAllReturned()
    {
        var input =
            "worktree /tmp/repo\nHEAD abc123\nbranch refs/heads/main\n\n" +
            "worktree /tmp/repo-feature\nHEAD def456\nbranch refs/heads/feature\n\n";
        var worktrees = ParsePorcelain(input);

        Assert.Equal(2, worktrees.Count);
        Assert.True(worktrees[0].IsMain);
        Assert.False(worktrees[1].IsMain);
        Assert.Equal("feature", worktrees[1].Branch);
    }

    [Fact]
    public void BareRepositoryIsMarkedBare()
    {
        var input = "worktree /srv/repo.git\nHEAD abc123\ndetached\nbare\n\n";
        var worktrees = ParsePorcelain(input);

        Assert.True(Assert.Single(worktrees).IsBare);
    }

    [Fact]
    public void DetachedHeadHasNoBranch()
    {
        var input = "worktree /tmp/repo\nHEAD abc123\ndetached\n\n";
        var worktrees = ParsePorcelain(input);

        Assert.Null(Assert.Single(worktrees).Branch);
    }

    [Fact]
    public void AbsentHeadIsNull()
    {
        var input = "worktree /tmp/repo\nbranch refs/heads/main\n\n";
        var worktrees = ParsePorcelain(input);

        Assert.Null(Assert.Single(worktrees).HeadCommit);
    }
}

[Trait("Category", "Integration")]
public class WorktreeDiscoveryTests
{
    [Fact]
    public async Task DiscoverFindsCommonDirAndMainWorktree()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("a.txt", "hello", commit: true);

        var discovery = new WorktreeDiscovery(repo.Git);
        var info = await discovery.DiscoverAsync(repo.Path, CancellationToken.None);

        Assert.Contains("rm-repo-", info.Name, StringComparison.Ordinal);
        Assert.False(info.CommonDir.Length == 0);

        var main = Assert.Single(info.Worktrees);
        Assert.True(main.IsMain);
        Assert.Equal((await repo.RunAsync("rev-parse", "HEAD")).Trim(), main.HeadCommit);
    }

    [Fact]
    public async Task LinkedWorktreeIsDiscovered()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("a.txt", "hello", commit: true);
        await repo.RunAsync("branch", "feature");
        var linkedDir = Directory.CreateTempSubdirectory("rm-linked-");
        try
        {
            await repo.RunAsync("worktree", "add", linkedDir.FullName, "feature");

            var discovery = new WorktreeDiscovery(repo.Git);
            var info = await discovery.DiscoverAsync(repo.Path, CancellationToken.None);

            Assert.Equal(2, info.Worktrees.Count);
            Assert.Contains(info.Worktrees, w => w.Branch == "feature" && !w.IsMain);
        }
        finally { linkedDir.Delete(recursive: true); }
    }
}
