using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class CompositeChunkerTests
{
    private static CompositeChunker NewComposite(int maxChars = 1200)
    {
        var options = new IndexerOptions { Chunking = new ChunkingOptions { MaxChars = maxChars } };
        var o = Options.Create(options);
        var lineWindows = new LineWindowChunker(o);
        return new CompositeChunker(
            new RoslynCSharpChunker(o, lineWindows),
            new MarkdownChunker(o, lineWindows),
            lineWindows,
            NullLogger<CompositeChunker>.Instance);
    }

    [Fact]
    public void CSharpGoesThroughTheRoslynChunker()
    {
        var chunks = NewComposite().Chunk("namespace N;\npublic class C\n{\n    public void M() { }\n}", "csharp");

        Assert.Single(chunks);
        Assert.Equal("N.C", chunks[0].Symbol);
    }

    [Fact]
    public void MarkdownGoesThroughTheMarkdownChunker()
    {
        var chunks = NewComposite().Chunk("# Title\n\nbody text here\n", "markdown");

        Assert.Single(chunks);
        Assert.Equal("Title", chunks[0].Symbol);
    }

    [Fact]
    public void UnknownLanguageFallsBackToLineWindows()
    {
        var chunks = NewComposite().Chunk("a\nb\nc", "python");

        Assert.Single(chunks);
        Assert.Null(chunks[0].Symbol);
    }

    [Fact]
    public void NullLanguageFallsBackToLineWindows()
    {
        var chunks = NewComposite().Chunk("a\nb\nc", null);

        Assert.Single(chunks);
    }

    [Fact]
    public void EmptyCSharpStillFallsBackToLineWindows()
    {
        // The Roslyn chunker returns nothing for empty input; Composite falls back to line windows.
        var chunks = NewComposite().Chunk("", "csharp");
        Assert.Empty(chunks);
    }
}