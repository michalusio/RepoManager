namespace RepoIndexer.Indexing;

/// <summary>
/// Safety net for LFS files the attribute check didn't catch (attributes edited after the fact, files committed as
/// pointers without a tracking rule, a checkout without git-lfs): the working copy of an LFS-managed file is a small
/// text "pointer" that must not be embedded as if it were source.
/// </summary>
public static class LfsPointer
{
    private static readonly byte[] Prefix = "version https://git-lfs.github.com/spec/"u8.ToArray();

    /// <summary>Pointers are ~130 bytes; the size bound avoids flagging a long document that merely quotes the header.</summary>
    public static bool IsPointer(ReadOnlySpan<byte> content) => content.Length < 1024 && content.StartsWith(Prefix);
}
