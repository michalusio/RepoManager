using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class IndexFormatTests
{
    [Fact]
    public void VersionIsPositive()
    {
        Assert.True(IndexFormat.Version > 0);
    }

    [Fact]
    public void VersionIsAtLeast4()
    {
        Assert.True(IndexFormat.Version >= 4);
    }
}