using RepoIndexer.Git;
using Xunit;

namespace RepoIndexer.Tests.Git;

[Trait("Category", "Integration")]
public class GitCliTests
{
    [Fact]
    public async Task RunReturnsStandardOutput()
    {
        await using var repo = await TestGitRepo.CreateAsync();

        var output = await repo.RunAsync("rev-parse", "--git-dir");

        Assert.False(string.IsNullOrWhiteSpace(output));
    }

    [Fact]
    public async Task FailureThrowsGitExceptionWithStderr()
    {
        await using var repo = await TestGitRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<GitException>(() => repo.RunAsync("rev-parse", "nonexistent-ref"));

        Assert.Contains("exited with", ex.Message);
    }

    [Fact]
    public async Task StdinIsDelivered()
    {
        await using var repo = await TestGitRepo.CreateAsync();

        // hash-object --stdin echoes the blob sha of whatever we feed it.
        var sha = (await repo.Git.RunAsync(repo.Path, "hello\n", CancellationToken.None, "hash-object", "--stdin")).Trim();

        Assert.Matches("^[0-9a-f]{40}$", sha);
    }

    [Fact]
    public void SplitNulDropsEmptyEntries()
    {
        Assert.Equal(new[] { "a", "b" }, GitCli.SplitNul("a\0b\0"));
        Assert.Empty(GitCli.SplitNul(""));
        Assert.Empty(GitCli.SplitNul("\0\0"));
    }
}