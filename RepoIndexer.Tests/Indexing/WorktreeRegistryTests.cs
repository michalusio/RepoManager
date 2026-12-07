using RepoIndexer.Git;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class WorktreeRegistryTests
{
    private static TrackedWorktree Track(int id, string path, string commonDir, string branch) =>
        new(id, PathUtil.Normalize(path), commonDir, new WorktreeInfo(PathUtil.Normalize(path), "abc", branch, IsMain: id == 1, IsBare: false));

    private static string TempRoot()
    {
        var d = Directory.CreateTempSubdirectory("rm-reg-");
        return d.FullName;
    }

    [Fact]
    public void ReplaceRepositoryAddsWorktrees()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            registry.ReplaceRepository(root, [Track(1, Path.Combine(root, "wt1"), root, "main")]);

            var w = Assert.Single(registry.All);
            Assert.Equal(1, w.Id);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReplaceRepositoryRemovesStaleWorktrees()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            registry.ReplaceRepository(root, [Track(1, Path.Combine(root, "wt1"), root, "main")]);
            registry.ReplaceRepository(root, [Track(2, Path.Combine(root, "wt2"), root, "feature")]);

            var w = Assert.Single(registry.All);
            Assert.Equal(2, w.Id);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReplaceRepositoryRaisesChangedOnlyOnChange()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            var changed = 0;
            registry.Changed += () => changed++;
            var wt = Track(1, Path.Combine(root, "wt1"), root, "main");

            registry.ReplaceRepository(root, [wt]);
            Assert.Equal(1, changed);

            registry.ReplaceRepository(root, [wt]); // same set -> no event
            Assert.Equal(1, changed);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ResolveFindsWorktreeByExactPath()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            registry.ReplaceRepository(root, [Track(1, Path.Combine(root, "wt1"), root, "main")]);

            Assert.NotNull(registry.Resolve(Path.Combine(root, "wt1")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ResolveFindsWorktreeByUniqueBranchName()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            registry.ReplaceRepository(root,
            [
                Track(1, Path.Combine(root, "wt1"), root, "main"),
                Track(2, Path.Combine(root, "wt2"), root, "feature"),
            ]);

            Assert.NotNull(registry.Resolve("feature"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ResolveReturnsNullForAmbiguousBranch()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            registry.ReplaceRepository(root,
            [
                Track(1, Path.Combine(root, "wt1"), root, "dup"),
                Track(2, Path.Combine(root, "wt2"), root, "dup"),
            ]);

            Assert.Null(registry.Resolve("dup"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FindResolvesPathsInsideTheWorktree()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            var wtPath = Path.Combine(root, "wt1");
            registry.ReplaceRepository(root, [Track(1, wtPath, root, "main")]);

            var found = registry.Find(Path.Combine(wtPath, "src", "deep", "File.cs"));

            Assert.NotNull(found);
            Assert.Equal(1, found.Id);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FindReturnsNullForUnknownSpec()
    {
        var registry = new WorktreeRegistry();
        Assert.Null(registry.Find("does-not-exist"));
    }

    [Fact]
    public void FindContainingPicksTheInnermostWorktree()
    {
        var registry = new WorktreeRegistry();
        var root = TempRoot();
        try
        {
            var outer = Path.Combine(root, "wt1");
            var inner = Path.Combine(outer, "nested");
            registry.ReplaceRepository(root,
            [
                Track(1, outer, root, "main"),
                Track(2, inner, root, "nested"),
            ]);

            var found = registry.FindContaining(Path.Combine(inner, "file.cs"));

            Assert.Equal(2, found!.Id);
        }
        finally { Directory.Delete(root, true); }
    }
}