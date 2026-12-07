using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class FileClassifierTests
{
    private static FileClassifier NewClassifier(Action<IndexerOptions>? configure = null)
    {
        var options = new IndexerOptions();
        configure?.Invoke(options);
        return new FileClassifier(Options.Create(options));
    }

    [Theory]
    [InlineData("a.cs", "csharp")]
    [InlineData("a.CS", "csharp")]
    [InlineData("a.md", "markdown")]
    [InlineData("a.ts", "typescript")]
    [InlineData("a.tsx", "typescript")]
    [InlineData("appsettings.json", "json")]
    [InlineData("a.yml", "yaml")]
    [InlineData("a.unknownext", null)]
    [InlineData("noextension", null)]
    public void DetectLanguageMapsKnownExtensions(string path, string? expected) =>
        Assert.Equal(expected, NewClassifier().DetectLanguage(path));

    [Fact]
    public void IsBinaryAssetMatchesOnFileName()
    {
        var c = NewClassifier();
        Assert.True(c.IsBinaryAsset("assets/logo.png"));
        Assert.True(c.IsBinaryAsset("logo.PNG"));
        Assert.False(c.IsBinaryAsset("logo.png.cs"));
    }

    [Fact]
    public void IsBinaryAssetWithSlashPatternMatchesWholePath()
    {
        var c = NewClassifier(o => o.BinaryPatterns.Add("vendor/*"));
        Assert.True(c.IsBinaryAsset("vendor/thing.bin"));
        Assert.False(c.IsBinaryAsset("other/thing.bin"));
    }

    [Fact]
    public void ClassifyPathFlagsSensitiveNamesFirst()
    {
        var c = NewClassifier();
        Assert.Equal(SkipReason.Sensitive, c.ClassifyPath(".env", 10));
        Assert.Equal(SkipReason.Sensitive, c.ClassifyPath("config/.env.local", 10));
        Assert.Equal(SkipReason.Sensitive, c.ClassifyPath("certs/server.pem", 10));
        Assert.Equal(SkipReason.Sensitive, c.ClassifyPath("id_rsa", 10));
    }

    [Fact]
    public void ClassifyPathFlagsBinaryAssets()
    {
        var c = NewClassifier();
        Assert.Equal(SkipReason.Binary, c.ClassifyPath("img/shot.jpg", 10));
        Assert.Equal(SkipReason.Binary, c.ClassifyPath("font.ttf", 10));
    }

    [Fact]
    public void ClassifyPathFlagsExcludedFiles()
    {
        var c = NewClassifier();
        Assert.Equal(SkipReason.Excluded, c.ClassifyPath("obj/Release/x.g.cs", 10));
        Assert.Equal(SkipReason.Excluded, c.ClassifyPath("pkg.lock", 10));
        Assert.Equal(SkipReason.Excluded, c.ClassifyPath("dist/app.min.js", 10));
    }

    [Fact]
    public void ClassifyPathFlagsOversizedFiles()
    {
        var c = NewClassifier(o => o.MaxFileBytes = 100);
        Assert.Equal(SkipReason.TooLarge, c.ClassifyPath("big.txt", 101));
        Assert.Equal(SkipReason.None, c.ClassifyPath("ok.txt", 100));
    }

    [Fact]
    public void ClassifyPathReturnsNoneForOrdinarySource()
    {
        var c = NewClassifier();
        Assert.Equal(SkipReason.None, c.ClassifyPath("src/Program.cs", 2048));
    }

    [Fact]
    public void SensitiveBeatsBinaryWhenBothApply()
    {
        // ".env.png" is not sensitive; use a filename matching both a sensitive and a binary pattern.
        var c = NewClassifier(o =>
        {
            o.SensitivePatterns.Add("*.png");
        });
        Assert.Equal(SkipReason.Sensitive, c.ClassifyPath("shot.png", 10));
    }

    [Fact]
    public void LooksBinaryDetectsNulByteInFirst8000Bytes()
    {
        var withNul = new byte[100];
        withNul[50] = 0;
        Assert.True(FileClassifier.LooksBinary(withNul));
    }

    [Fact]
    public void LooksBinaryIgnoresNulAfter8000Bytes()
    {
        var withLateNul = Enumerable.Repeat((byte)'x', 9000).ToArray();
        withLateNul[8500] = 0;
        Assert.False(FileClassifier.LooksBinary(withLateNul));
    }

    [Fact]
    public void LooksBinaryIsFalseForUtf8Text()
    {
        var text = "hello wörld\nsecond line"u8.ToArray();
        Assert.False(FileClassifier.LooksBinary(text));
    }
}