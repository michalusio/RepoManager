using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class MarkdownChunkerTests
{
    private static MarkdownChunker NewChunker(int maxChars = 1200)
    {
        var options = new IndexerOptions
        {
            Chunking = new ChunkingOptions { MaxChars = maxChars }
        };
        var lineWindows = new LineWindowChunker(Options.Create(options));
        return new MarkdownChunker(Options.Create(options), lineWindows);
    }

    [Fact]
    public void EmptyInputYieldsNoChunks()
    {
        Assert.Empty(NewChunker().Chunk("", "markdown"));
    }

    [Fact]
    public void SmallDocIsOneChunk()
    {
        var doc = "# Title\n\nSome text here.\n\nMore text.\n";
        var chunks = NewChunker().Chunk(doc, "markdown");
        Assert.Single(chunks);
    }

    [Fact]
    public void ChunkCarriesHeadingTrailAsSymbol()
    {
        // Sections big enough to not be merged (minSectionChars = budget/4 = 25).
        var doc = "# Install\n\nSome intro paragraph for the install section.\n\n## Docker\n\nChild body text here.\n";
        var chunks = NewChunker(maxChars: 100).Chunk(doc, "markdown");

        Assert.Contains(chunks, c => c.Symbol == "Install > Docker");
        Assert.Contains(chunks, c => c.Symbol == "Install");
    }

    [Fact]
    public void HeadingsInsideFencedCodeBlocksAreIgnored()
    {
        var doc = "# Real\n\n```bash\n# not a heading\necho hi\n```\n\n## Also real\n\ntext\n";
        var chunks = NewChunker().Chunk(doc, "markdown");
        // Two real headings → at most 2 sections, the fenced heading is not a section break.
        Assert.True(chunks.Count <= 2);
    }

    [Fact]
    public void FrontMatterStaysWithTheFirstSection()
    {
        var doc = "---\ntitle: Test\n---\n\n# Heading\n\ntext\n";
        var chunks = NewChunker().Chunk(doc, "markdown");
        Assert.Single(chunks);
        Assert.Contains("title: Test", chunks[0].Content);
    }

    [Fact]
    public void TinySectionsAreMergedIntoNeighbour()
    {
        var doc = "# A\n\n## B\n\nShort.\n\n## C\n\nAlso short.\n";
        var chunks = NewChunker(maxChars: 2000).Chunk(doc, "markdown");
        // B and C are tiny; they merge into one chunk.
        Assert.True(chunks.Count <= 2);
    }

    [Fact]
    public void HugeSectionSplitsAtParagraphBoundaries()
    {
        var paragraph = "word " + new string('.', 200);
        var doc = "# Big\n\n" + string.Join("\n\n", Enumerable.Repeat(paragraph, 20)) + "\n";
        var chunks = NewChunker(maxChars: 300).Chunk(doc, "markdown");
        Assert.True(chunks.Count > 1);
        foreach (var c in chunks) Assert.True(c.Content.Length <= 300 + 50); // Allow some tolerance
    }

    [Fact]
    public void ChunkOffsetsAreCorrect()
    {
        var doc = "# One\n\npara1\n\npara2\n";
        var chunks = NewChunker().Chunk(doc, "markdown");
        Assert.Single(chunks);
        // StartLine is 1-based; Line ending at the last line.
        Assert.Equal(1, chunks[0].StartLine);
        Assert.Equal(5, chunks[0].EndLine);
    }

    [Fact]
    public void SetextHeadingsAreNotRecognised()
    {
        var doc = "Title\n=====\n\nSome text.\n\nAnother\n-------\n\nmore text.\n";
        var chunks = NewChunker().Chunk(doc, "markdown");
        // Without ATX headings, the whole doc is one section.
        Assert.Single(chunks);
    }

    [Fact]
    public void ContextMentionsMergedSections()
    {
        var doc = "# Main\n\n## A\n\nShort a.\n\n## B\n\nShort b.\n\n## C\n\nShort c.\n";
        var chunks = NewChunker(maxChars: 2000).Chunk(doc, "markdown");
        var withContext = chunks.FirstOrDefault(c => c.Context is not null && c.Context.Contains('('));
        // At least one chunk should mention merged sections in context.
        Assert.NotNull(withContext);
    }
}