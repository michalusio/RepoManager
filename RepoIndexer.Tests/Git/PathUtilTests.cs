using RepoIndexer.Git;
using Xunit;

namespace RepoIndexer.Tests.Git;

public class PathUtilTests
{
    [Fact]
    public void NormalizeStripsTrailingSeparator()
    {
        var dir = Directory.CreateTempSubdirectory("rm-pathutil-");
        try
        {
            var withSep = dir.FullName + Path.DirectorySeparatorChar;
            Assert.Equal(dir.FullName, PathUtil.Normalize(withSep));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void NormalizeMakesRelativePathsAbsolute()
    {
        var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath("some/relative/path"));
        Assert.Equal(expected, PathUtil.Normalize("some/relative/path"));
    }

    [Fact]
    public void NormalizeResolvesDotDotSegments()
    {
        var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine("a", "b", "..", "c")));
        Assert.Equal(expected, PathUtil.Normalize(Path.Combine("a", "b", "..", "c")));
    }

    [Fact]
    public void NormalizeConvertsForwardSlashPathOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal(Path.GetFullPath(@"x\y\z"), PathUtil.Normalize("x/y/z"));
    }

    [Fact]
    public void NormalizeMapsMsysDriveFormOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        // GetFullPath keeps the drive-letter case from the input ("/c" → "c:"), which is fine on Windows.
        Assert.Equal(Path.GetFullPath(@"c:\Users\me"), PathUtil.Normalize("/c/Users/me"));
        Assert.True(PathUtil.Comparer.Equals(@"C:\Users\me", PathUtil.Normalize("/c/Users/me")));
    }

    [Fact]
    public void NormalizeMapsBareMsysDriveOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.True(PathUtil.Comparer.Equals(PathUtil.Normalize("C:/"), PathUtil.Normalize("/c")));
    }

    [Fact]
    public void IsUnderIsTrueForNestedDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "root-a");
        var nested = Path.Combine(root, "src", "deep");
        Assert.True(PathUtil.IsUnder(nested, root));
    }

    [Fact]
    public void IsUnderIsTrueForTheRootItself()
    {
        var root = Path.Combine(Path.GetTempPath(), "root-b");
        Assert.True(PathUtil.IsUnder(root, root));
        Assert.True(PathUtil.IsUnder(root + Path.DirectorySeparatorChar, root));
    }

    [Fact]
    public void IsUnderIsFalseForSiblingSharingAPrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), "a", "b");
        var sibling = Path.Combine(Path.GetTempPath(), "a", "bc");
        Assert.False(PathUtil.IsUnder(sibling, root));
    }

    [Fact]
    public void IsUnderIsFalseForParent()
    {
        var root = Path.Combine(Path.GetTempPath(), "a", "b");
        var parent = Path.Combine(Path.GetTempPath(), "a");
        Assert.False(PathUtil.IsUnder(parent, root));
    }

    [Fact]
    public void IsUnderIsFalseWhenDotDotEscapesTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "root-c");
        var escape = Path.Combine(root, "..", "elsewhere");
        Assert.False(PathUtil.IsUnder(escape, root));
    }

    [Fact]
    public void IsUnderRespectsOperatingSystemCaseSensitivity()
    {
        var lower = Path.Combine(Path.GetTempPath(), "rootcase", "sub");
        var upper = Path.Combine(Path.GetTempPath(), "ROOTCASE", "sub");

        if (OperatingSystem.IsWindows())
            Assert.True(PathUtil.IsUnder(upper, lower));
        else
            Assert.False(PathUtil.IsUnder(upper, lower));

        Assert.Equal(OperatingSystem.IsWindows(), PathUtil.Comparer.Equals("X", "x"));
    }

    [Fact]
    public void ToRepoRelativeYieldsForwardSlashesOnAllOses()
    {
        var root = Path.Combine(Path.GetTempPath(), "repo-root");
        var file = Path.Combine(root, "src", "dir", "File.cs");

        var relative = PathUtil.ToRepoRelative(file, root);

        Assert.Equal("src/dir/File.cs", relative);
        Assert.DoesNotContain('\\', relative);
    }
}