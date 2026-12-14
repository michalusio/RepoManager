using RepoIndexer.Infrastructure;
using Xunit;

namespace RepoIndexer.Tests;

public class LoopbackAuthTests : IDisposable
{
    private readonly string _tokenFile = Path.Combine(Path.GetTempPath(), $"loopback-token-{Guid.NewGuid():N}.txt");

    public LoopbackAuthTests()
    {
        LoopbackAuth.TokenPathOverride = _tokenFile;
    }

    public void Dispose()
    {
        LoopbackAuth.TokenPathOverride = null;
        if (File.Exists(_tokenFile)) File.Delete(_tokenFile);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    public void Accepts_loopback_hosts(string host) => Assert.True(LoopbackAuth.IsLoopbackHost(host));

    [Theory]
    [InlineData("attacker.example.com")] // DNS rebinding: page domain resolves to 127.0.0.1, Host is the domain
    [InlineData("localhost.evil.com")]
    [InlineData("127.0.0.1.evil.com")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects_non_loopback_hosts(string? host) => Assert.False(LoopbackAuth.IsLoopbackHost(host));

    [Fact]
    public void Creates_token_once_and_reads_it_back()
    {
        var token = LoopbackAuth.GetOrCreateToken();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Matches("^[0-9A-Fa-f]{64}$", token);
        Assert.Equal(token, LoopbackAuth.GetOrCreateToken()); // second call reads, doesn't create
        Assert.Equal(token, LoopbackAuth.TryReadToken());
    }

    [Fact]
    public void TryReadToken_returns_null_when_file_missing()
    {
        Assert.Null(LoopbackAuth.TryReadToken());
    }

    [Fact]
    public void HasValidToken_requires_exact_bearer_match()
    {
        var token = LoopbackAuth.GetOrCreateToken();
        Assert.True(LoopbackAuth.HasValidToken($"Bearer {token}", token));
        Assert.True(LoopbackAuth.HasValidToken($"bearer {token}", token) is false); // case-sensitive scheme
        Assert.False(LoopbackAuth.HasValidToken("Bearer wrong-token", token));
        Assert.False(LoopbackAuth.HasValidToken(null, token));
        Assert.False(LoopbackAuth.HasValidToken(token, token)); // missing the scheme
    }
}
