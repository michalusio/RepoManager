using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Git;
using Xunit;

namespace RepoIndexer.Tests.Git;

[Trait("Category", "Integration")]
public class LfsDetectorTests
{
    private static LfsDetector NewDetector(bool skipGitLfs = true)
    {
        var git = new GitCli(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitCli>.Instance);
        return new LfsDetector(git, Options.Create(new IndexerOptions { SkipGitLfs = skipGitLfs }));
    }

    [Fact]
    public async Task LfsRuleMakesFilesLfsManaged()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync(".gitattributes", "*.bin filter=lfs diff=lfs merge=lfs -text\n", commit: true);
        await repo.WriteAsync("tool.bin", "data", commit: true);
        await repo.WriteAsync("code.cs", "class C {}", commit: true);

        var lfs = NewDetector();
        // .gitattributes must be among the candidates (that is how WorkingTreeSnapshotter calls it):
        // the detector fingerprints the attributes files it is given.
        var result = await lfs.FindAsync(repo.Path, [".gitattributes", "tool.bin", "code.cs"], CancellationToken.None);

        Assert.Contains("tool.bin", result);
        Assert.DoesNotContain("code.cs", result);
    }

    [Fact]
    public async Task FileWithoutAttributesIsNotLfs()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("code.cs", "class C {}", commit: true);

        var lfs = NewDetector();
        var result = await lfs.FindAsync(repo.Path, ["code.cs"], CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task SkipGitLfsDisabledReturnsNothing()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync(".gitattributes", "*.bin filter=lfs -text\n", commit: true);
        await repo.WriteAsync("tool.bin", "data", commit: true);

        var lfs = NewDetector(skipGitLfs: false);
        var result = await lfs.FindAsync(repo.Path, [".gitattributes", "tool.bin"], CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task EmptyCandidatesReturnEmptyWithoutQuerying()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync(".gitattributes", "*.bin filter=lfs -text\n", commit: true);

        var lfs = NewDetector();
        var result = await lfs.FindAsync(repo.Path, [], CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task NestedGitAttributesRuleApplies()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync("sub/.gitattributes", "*.bin filter=lfs -text\n");
        await repo.WriteAsync("sub/tool.bin", "data");
        await repo.WriteAsync("top.bin", "data");

        var lfs = NewDetector();
        var result = await lfs.FindAsync(repo.Path, ["sub/.gitattributes", "sub/tool.bin", "top.bin"], CancellationToken.None);

        Assert.Contains("sub/tool.bin", result);
        Assert.DoesNotContain("top.bin", result);
    }

    [Fact]
    public async Task CachedAnswersSurviveRepeatedCalls()
    {
        await using var repo = await TestGitRepo.CreateAsync();
        await repo.WriteAsync(".gitattributes", "*.bin filter=lfs -text\n", commit: true);
        await repo.WriteAsync("tool.bin", "data", commit: true);
        await repo.WriteAsync("code.cs", "class C {}", commit: true);

        var lfs = NewDetector();
        var first = await lfs.FindAsync(repo.Path, [".gitattributes", "tool.bin", "code.cs"], CancellationToken.None);
        var second = await lfs.FindAsync(repo.Path, [".gitattributes", "tool.bin", "code.cs"], CancellationToken.None);

        Assert.Equal(first, second);
    }
}