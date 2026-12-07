using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Git;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Git;

[Trait("Category", "Integration")]
public class WorkingTreeSnapshotterTests
{
    private static (WorkingTreeSnapshotter Snapshotter, FileClassifier Classifier) NewSnapshotter(bool skipGitLfs = true)
    {
        var options = new IndexerOptions { SkipGitLfs = skipGitLfs };
        var o = Options.Create(options);
        var git = new GitCli(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitCli>.Instance);
        var classifier = new FileClassifier(o);
        var lfs = new LfsDetector(git, o);
        return (new WorkingTreeSnapshotter(git, classifier, lfs), classifier);
    }

    [Fact]
    public async Task SnapshotReflectsHeadContent()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("a.txt", "hello", commit: true);
        await repo.WriteAsync("src/b.cs", "class B {}", commit: true);

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);

        Assert.Equal(2, snapshot.Count);
        Assert.True(snapshot.ContainsKey("a.txt"));
        Assert.True(snapshot.ContainsKey("src/b.cs"));

        // SHAs match `git hash-object` of the committed content (git blob hashing).
        var shaA = (await repo.RunAsync("rev-parse", "HEAD:a.txt")).Trim();
        Assert.Equal(shaA, snapshot["a.txt"]);
    }

    [Fact]
    public async Task DirtyWorkingTreeIsDetectedWithWorkingContent()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("a.txt", "original", commit: true);
        await File.WriteAllTextAsync(repo.FullPath("a.txt"), "modified");

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);

        var headSha = (await repo.RunAsync("rev-parse", "HEAD:a.txt")).Trim();
        var workSha = (await repo.RunAsync("hash-object", "--", "a.txt")).Trim();
        Assert.NotEqual(headSha, workSha);
        Assert.Equal(workSha, snapshot["a.txt"]);
    }

    [Fact]
    public async Task UntrackedNonIgnoredFilesAreIncluded()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("a.txt", "hello", commit: true);
        await File.WriteAllTextAsync(repo.FullPath("untracked.txt"), "new");

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);

        Assert.True(snapshot.ContainsKey("untracked.txt"));
    }

    [Fact]
    public async Task IgnoredFilesAreExcluded()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync(".gitignore", "secret.txt\n", commit: true);
        await File.WriteAllTextAsync(repo.FullPath("secret.txt"), "ignored");

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);

        Assert.False(snapshot.ContainsKey("secret.txt"));
    }

    [Fact]
    public async Task DeletedTrackedFilesDropOut()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("a.txt", "hello", commit: true);
        await repo.WriteAsync("b.txt", "world", commit: true);
        File.Delete(repo.FullPath("a.txt"));

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);

        Assert.False(snapshot.ContainsKey("a.txt"));
        Assert.True(snapshot.ContainsKey("b.txt"));
    }

    [Fact]
    public async Task BinaryAssetsNeverEnterTheSnapshot()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("logo.png", "not really a png but flagged by name", commit: true);
        await repo.WriteAsync("readme.md", "text", commit: true);

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);

        Assert.False(snapshot.ContainsKey("logo.png"));
        Assert.True(snapshot.ContainsKey("readme.md"));
    }

    [Fact]
    public async Task LfsPointerFilesAreLeftOut()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync(".gitattributes", "*.bin filter=lfs diff=lfs merge=lfs -text\n");
        await repo.WriteAsync("tool.bin",
            "version https://git-lfs.github.com/spec/v1\n" +
            "oid sha256:9c1ce50e663d35b1d4a8ee3f73b01b1e40aa47b9b23d3f5a9d3b54d300a53a72\n" +
            "size 22022786\n");

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);

        Assert.False(snapshot.ContainsKey("tool.bin"));
    }

    [Fact]
    public async Task EmptyRepositoryYieldsEmptySnapshotAndNullHead()
    {
        await using var repo = await TestGitRepo.CreateAsync();

        var (snapshotter, _) = NewSnapshotter();
        var snapshot = await snapshotter.CaptureAsync(repo.Path, CancellationToken.None);
        var head = await snapshotter.GetHeadAsync(repo.Path, CancellationToken.None);

        Assert.Empty(snapshot);
        Assert.Null(head);
    }

    [Fact]
    public async Task GetHeadReturnsCommitSha()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("a.txt", "hello", commit: true);

        var (snapshotter, _) = NewSnapshotter();
        var head = await snapshotter.GetHeadAsync(repo.Path, CancellationToken.None);

        Assert.Equal((await repo.RunAsync("rev-parse", "HEAD")).Trim(), head);
    }
}