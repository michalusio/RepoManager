using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class SymbolExtractorTests
{
    private readonly SymbolExtractor _extractor = new();

    [Fact]
    public void EmptyFileYieldsNoSymbols()
    {
        Assert.Empty(_extractor.Extract("", "csharp"));
    }

    [Fact]
    public void NonCSharpLanguageYieldsNoSymbols()
    {
        Assert.Empty(_extractor.Extract("hello", "python"));
    }

    [Fact]
    public void ExtractsClassMethodAndPropertyNames()
    {
        var code = """
            namespace Acme;

            public class Widget
            {
                public int Count { get; set; }

                public void Run() { }
            }
            """;
        var symbols = _extractor.Extract(code, "csharp");

        var cls = symbols.Single(s => s.Kind == "class");
        Assert.Equal("Widget", cls.Name);
        Assert.Equal("Acme.Widget", cls.QualifiedName);

        var prop = symbols.Single(s => s.Kind == "property");
        Assert.Equal("Count", prop.Name);
        Assert.Equal("Acme.Widget.Count", prop.QualifiedName);

        var method = symbols.Single(s => s.Kind == "method");
        Assert.Equal("Run", method.Name);
        Assert.Equal("Acme.Widget.Run", method.QualifiedName);
    }

    [Fact]
    public void SpansCoverTheDeclaration()
    {
        var code = "public class C\n{\n    public void M() { }\n}";
        var symbols = _extractor.Extract(code, "csharp");

        var method = symbols.Single(s => s.Name == "M");
        Assert.Equal(3, method.StartLine);
        Assert.Equal(3, method.EndLine);
    }

    [Fact]
    public void NestedTypesGetFullScope()
    {
        var code = """
            namespace N;

            public class Outer
            {
                public class Inner
                {
                    public void M() { }
                }
            }
            """;
        var symbols = _extractor.Extract(code, "csharp");

        Assert.Equal("N.Outer.Inner", symbols.Single(s => s.Name == "Inner").QualifiedName);
        Assert.Equal("N.Outer.Inner.M", symbols.Single(s => s.Name == "M").QualifiedName);
    }

    [Fact]
    public void PartialClassesProduceOneRecordPerDeclaration()
    {
        var code = """
            public partial class P { public void A() { } }
            public partial class P { public void B() { } }
            """;
        var symbols = _extractor.Extract(code, "csharp");

        Assert.Equal(2, symbols.Count(s => s.Name == "P"));
    }

    [Fact]
    public void DuplicateNamesInDifferentScopesAreKept()
    {
        var code = """
            public class A { public void Run() { } }
            public class B { public void Run() { } }
            """;
        var symbols = _extractor.Extract(code, "csharp");

        Assert.Equal(2, symbols.Count(s => s.Name == "Run"));
        Assert.Contains(symbols, s => s.QualifiedName == "A.Run");
        Assert.Contains(symbols, s => s.QualifiedName == "B.Run");
    }

    [Fact]
    public void SignatureIsBodyFree()
    {
        var code = "public class C\n{\n    public int Add(int a, int b) { return a + b; }\n}";
        var symbols = _extractor.Extract(code, "csharp");

        var method = symbols.Single(s => s.Name == "Add");
        Assert.NotNull(method.Signature);
        Assert.DoesNotContain("return", method.Signature);
    }

    [Fact]
    public void FieldsAreExtractedIndividually()
    {
        var code = "public class C\n{\n    private int _x, _y;\n}";
        var symbols = _extractor.Extract(code, "csharp");

        Assert.Contains(symbols, s => s.Name == "_x" && s.Kind == "field");
        Assert.Contains(symbols, s => s.Name == "_y" && s.Kind == "field");
    }

    [Fact]
    public void ConstructorHasCtorName()
    {
        var code = "public class C\n{\n    public C() { }\n}";
        var symbols = _extractor.Extract(code, "csharp");

        Assert.Contains(symbols, s => s.Kind == "constructor" && s.Name == "C");
    }
}