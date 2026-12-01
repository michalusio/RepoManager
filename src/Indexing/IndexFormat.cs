namespace RepoIndexer.Indexing;

/// <summary>
/// Bump <see cref="Version"/> whenever chunking or symbol extraction changes in a way that should apply to files
/// that are already indexed. Blobs stored with an older version are re-chunked and re-embedded once, the next time
/// their worktree is scanned. (Git blob SHAs don't change when *we* change, so nothing else would revisit them.)
///
/// 1 = line windows   2 = + Roslyn C# chunker   3 = + Markdown chunker, symbols table   4 = long lines split instead of truncated
/// </summary>
public static class IndexFormat
{
    public const int Version = 4;
}
