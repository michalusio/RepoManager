using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class LineWindowChunkerTests
{
    private static LineWindowChunker NewChunker(int maxLines = 5, int overlap = 1, int maxChars = 1200)
    {
        var options = new IndexerOptions
        {
            Chunking = new ChunkingOptions { MaxLines = maxLines, OverlapLines = overlap, MaxChars = maxChars }
        };
        return new LineWindowChunker(Options.Create(options));
    }

    [Fact]
    public void EmptyInputYieldsNoChunks()
    {
        Assert.Empty(NewChunker().Chunk("", "text"));
        Assert.Empty(NewChunker().Chunk("\n\n\n", "text"));
    }

    [Fact]
    public void SmallInputIsOneChunkWithCorrectLineNumbers()
    {
        var chunker = NewChunker();
        var chunks = chunker.Chunk("a\nb\nc", "text");
        Assert.Single(chunks);
        Assert.Equal(1, chunks[0].StartLine);
        Assert.Equal(3, chunks[0].EndLine);
        Assert.Equal("a\nb\nc", chunks[0].Content);
    }

    [Fact]
    public void InputAtExactlyTheWindowIsOneChunk()
    {
        var chunker = NewChunker(maxLines: 3, overlap: 0);
        var chunks = chunker.Chunk("a\nb\nc", "text");
        Assert.Single(chunks);
    }

    [Fact]
    public void InputOverTheWindowSplitsWithOverlap()
    {
        var chunker = NewChunker(maxLines: 3, overlap: 1);
        var chunks = chunker.Chunk("1\n2\n3\n4\n5", "text");
        Assert.True(chunks.Count > 1);
        // Every chunk's line range is file-absolute and inside the file.
        foreach (var c in chunks)
        {
            Assert.True(c.StartLine >= 1);
            Assert.True(c.EndLine <= 5);
        }
    }

    [Fact]
    public void ChunksAreOrderedByOrdinal()
    {
        var chunker = NewChunker(maxLines: 2, overlap: 0);
        var chunks = chunker.Chunk(Enumerable.Range(1, 10).Select(i => $"line {i}").Aggregate((a, b) => a + "\n" + b), "text");
        for (var i = 0; i < chunks.Count; i++) Assert.Equal(i, chunks[i].Ordinal);
    }

    [Fact]
    public void LongLineIsSplitRatherThanDropped()
    {
        var chunker = NewChunker(maxLines: 2, overlap: 0, maxChars: 20);
        var longLine = new string('x', 300);
        var chunks = chunker.Chunk(longLine, "text");
        Assert.True(chunks.Count > 1);
        // All non-whitespace content survives across the pieces.
        Assert.Equal(longLine.Length, chunks.Sum(c => c.Content.Trim().Length));
    }

    [Fact]
    public void OverlapProducesSharedLinesBetweenConsecutiveWindows()
    {
        var chunker = NewChunker(maxLines: 3, overlap: 1);
        var chunks = chunker.Chunk("a\nb\nc\nd\ne\nf", "text");
        Assert.True(chunks.Count >= 2);
        // With MaxLines=3 OverlapLines=1, step=2: first window is lines 1-3, second is 3-5.
        Assert.Equal(1, chunks[0].StartLine);
        Assert.Equal(3, chunks[0].EndLine);
        Assert.Equal(3, chunks[1].StartLine);
    }
}