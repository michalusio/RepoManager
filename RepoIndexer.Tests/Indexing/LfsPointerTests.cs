using System.Text;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class LfsPointerTests
{
    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    private const string RealPointer =
        "version https://git-lfs.github.com/spec/v1\n" +
        "oid sha256:9c1ce50e663d35b1d4a8ee3f73b01b1e40aa47b9b23d3f5a9d3b54d300a53a72\n" +
        "size 22022786\n";

    [Fact]
    public void RealLfsPointerHeaderUnder1024BytesIsDetected()
    {
        Assert.True(LfsPointer.IsPointer(Bytes(RealPointer)));
    }

    [Fact]
    public void HeaderRefusedAt1024BytesOrMore()
    {
        var justUnder = Bytes(RealPointer + new string('x', 1024 - Bytes(RealPointer).Length - 1));
        Assert.True(LfsPointer.IsPointer(justUnder));

        var exactly = Bytes(RealPointer + new string('x', 1024 - Bytes(RealPointer).Length));
        Assert.False(LfsPointer.IsPointer(exactly));
    }

    [Fact]
    public void DifferentVersionPrefixIsNotAPointer()
    {
        var content = Bytes("version https://example.com/spec/v1\noid sha256:abc\nsize 1\n");
        Assert.False(LfsPointer.IsPointer(content));
    }

    [Fact]
    public void EmptyContentIsNotAPointer()
    {
        Assert.False(LfsPointer.IsPointer(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void HeaderQuotedInALongDocumentIsNotAPointer()
    {
        var doc = "See the LFS pointer format:\nversion https://git-lfs.github.com/spec/v1\n" +
                  new string('y', 1200);
        Assert.False(LfsPointer.IsPointer(Bytes(doc)));
    }

    [Fact]
    public void PrefixMatchedCaseSensitively()
    {
        Assert.False(LfsPointer.IsPointer(Bytes("VERSION https://git-lfs.github.com/spec/v1\n")));
    }
}