using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

public class FileLeasesTests
{
    private static string TempFile()
    {
        var dir = Directory.CreateTempSubdirectory("fileleases-").FullName;
        return Path.Combine(dir, "a.txt");
    }

    [Fact]
    public void FirstOwnerAcquiresLease()
    {
        var f = new FileLeases();
        var ok = f.TryAcquire("s1", "Alice", TempFile(), out var heldBy, out var note);
        Assert.True(ok);
        Assert.Null(heldBy);
        Assert.Null(note);
    }

    [Fact]
    public void SecondOwnerIsRefusedWhileHeld()
    {
        var f = new FileLeases();
        var full = TempFile();
        Assert.True(f.TryAcquire("s1", "Alice", full, out _, out _));
        var ok = f.TryAcquire("s2", "Bob", full, out var heldBy, out _);
        Assert.False(ok);
        Assert.Equal("Alice", heldBy);
    }

    [Fact]
    public void ReleaseFreesLeaseForAnotherOwner()
    {
        var f = new FileLeases();
        var full = TempFile();
        Assert.True(f.TryAcquire("s1", "Alice", full, out _, out _));
        f.Release("s1");
        Assert.True(f.TryAcquire("s2", "Bob", full, out var heldBy, out _));
        Assert.Null(heldBy);
    }

    [Fact]
    public void SameOwnerMayReacquire()
    {
        var f = new FileLeases();
        var full = TempFile();
        Assert.True(f.TryAcquire("s1", "Alice", full, out _, out _));
        Assert.True(f.TryAcquire("s1", "Alice", full, out _, out _));
    }

    [Fact]
    public void DifferentPathsWithoutGitHaveNoCrossWorktreeNote()
    {
        var f = new FileLeases();
        Assert.True(f.TryAcquire("s1", "Alice", TempFile(), out _, out _));
        Assert.True(f.TryAcquire("s2", "Bob", TempFile(), out _, out var note));
        Assert.Null(note);
    }
}