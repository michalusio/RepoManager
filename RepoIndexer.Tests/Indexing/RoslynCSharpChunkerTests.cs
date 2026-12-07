using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class RoslynCSharpChunkerTests
{
    private static RoslynCSharpChunker NewChunker(int maxChars = 1200)
    {
        var options = new IndexerOptions
        {
            Chunking = new ChunkingOptions { MaxChars = maxChars }
        };
        var lineWindows = new LineWindowChunker(Options.Create(options));
        return new RoslynCSharpChunker(Options.Create(options), lineWindows);
    }

    [Fact]
    public void EmptyInputYieldsNoChunks()
    {
        Assert.Empty(NewChunker().Chunk("", "csharp"));
    }

    [Fact]
    public void SmallClassIsOneChunkWithQualifiedName()
    {
        var code = """
            namespace MyApp;

            public class Foo
            {
                public void Bar() { }
            }
            """;
        var chunks = NewChunker().Chunk(code, "csharp");
        Assert.Single(chunks);
        Assert.Equal("MyApp.Foo", chunks[0].Symbol);
    }

    [Fact]
    public void MultiMethodClassSplitsPerMemberWhenOverBudget()
    {
        var code = """
            namespace MyApp;

            public class Big
            {
                public void A() { Console.WriteLine("A"); }
                public void B() { Console.WriteLine("B"); }
                public void C() { Console.WriteLine("C"); }
                public void D() { Console.WriteLine("D"); }
            }
            """;
        var chunks = NewChunker(maxChars: 50).Chunk(code, "csharp");
        Assert.True(chunks.Count > 1);
    }

    [Fact]
    public void SyntaxErrorsDoNotThrow()
    {
        var bad = "public class Broken { void Foo( { }";
        var chunks = NewChunker().Chunk(bad, "csharp"); // Should not throw.
        Assert.NotNull(chunks);
    }

    [Fact]
    public void SymbolIsQualifiedWithNamespace()
    {
        var code = """
            namespace A.B;

            public class C
            {
                public void M() { }
            }
            """;
        var chunks = NewChunker().Chunk(code, "csharp");
        Assert.Single(chunks);
        Assert.Equal("A.B.C", chunks[0].Symbol);
    }

    [Fact]
    public void AdjacentSmallMembersArePacked()
    {
        var code = """
            public class Small
            {
                public int A { get; set; }
                public int B { get; set; }
                public int C { get; set; }
            }
            """;
        var chunks = NewChunker(maxChars: 1200).Chunk(code, "csharp");
        Assert.Single(chunks);
    }

    [Fact]
    public void LineNumbersAreCorrect()
    {
        var code = "public class Simple\n{\n    public void M() { }\n}";
        var chunks = NewChunker().Chunk(code, "csharp");
        Assert.Single(chunks);
        Assert.Equal(1, chunks[0].StartLine);
    }

    [Fact]
    public void NestedTypeHasQualifiedSymbol()
    {
        var code = """
            public class Outer
            {
                public class Inner
                {
                    public void M() { }
                }
            }
            """;
        var chunks = NewChunker(maxChars: 30).Chunk(code, "csharp");
        Assert.All(chunks, c => Assert.Contains("Outer", c.Symbol ?? ""));
    }
}