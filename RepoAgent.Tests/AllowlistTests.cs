using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>Path allowlists of the built-in file tools: empty list allows everything, otherwise glob patterns decide.</summary>
public class AllowlistTests
{
    // ------------------------------------------------- Read allowlist

    [Theory]
    [InlineData(new string[0], "docs/readme.md", true)]
    [InlineData(new[] { "docs/**" }, "docs/readme.md", true)]
    [InlineData(new[] { "docs/**" }, "docs/sub/deep.md", true)]
    [InlineData(new[] { "*.md" }, "readme.md", true)]
    [InlineData(new[] { "*.md" }, "docs/readme.md", false)]
    [InlineData(new[] { "src/**.cs" }, "src/Agent/BuiltInTools.cs", true)]
    [InlineData(new[] { "src/**.cs" }, "src/Agent/notes.txt", false)]
    [InlineData(new[] { "**/*.json" }, "a/b/c.json", true)]
    public void ReadAllowlistGovernsRead(string[] patterns, string path, bool allowed)
    {
        using var fx = new ToolsFixture();
        fx.Config.SetReadAllowlist(patterns);
        fx.WriteFile(path, "content");

        var result = fx.Tools.Read(path);
        Assert.True(allowed == !result.StartsWith("Error: the Read allowlist"), result);
        if (allowed) Assert.Contains("1\tcontent", result);
    }

    [Fact]
    public void EmptyReadAllowlistAllowsEverything()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("any/where.txt", "x");
        Assert.Contains("1\tx", fx.Tools.Read("any/where.txt"));
    }

    // ------------------------------------------------- Write/Edit allowlist

    [Theory]
    [InlineData(new string[0], "src/new.cs", true)]
    [InlineData(new[] { "src/**" }, "src/new.cs", true)]
    [InlineData(new[] { "src/**" }, "tests/new.cs", false)]
    [InlineData(new[] { "*.tmp" }, "scratch.tmp", true)]
    [InlineData(new[] { "*.tmp" }, "scratch.cs", false)]
    public void WriteAllowlistGovernsWrite(string[] patterns, string path, bool allowed)
    {
        using var fx = new ToolsFixture();
        fx.Config.SetWriteAllowlist(patterns);

        var result = fx.Tools.Write(path, "content");
        if (allowed) Assert.StartsWith("Created", result);
        else Assert.StartsWith("Error: the Write/Edit allowlist", result);
    }

    [Fact]
    public void WriteAllowlistAlsoGovernsEdit()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("src/a.cs", "hello");
        fx.Config.SetWriteAllowlist(["tests/**"]);

        fx.Tools.Read("src/a.cs"); // reading is unaffected by the write allowlist
        var result = fx.Tools.Edit("src/a.cs", "hello", "goodbye");
        Assert.StartsWith("Error: the Write/Edit allowlist", result);
    }

    // ------------------------------------------------- independence

    [Fact]
    public void ReadAllowlistDoesNotGovernWriteAndViceVersa()
    {
        using var fx = new ToolsFixture();
        fx.Config.SetReadAllowlist(["docs/**"]);
        Assert.StartsWith("Created", fx.Tools.Write("src/a.cs", "x")); // write allowlist empty: allowed

        fx.Config.SetWriteAllowlist(["src/**"]);
        fx.WriteFile("docs/readme.md", "hello");
        var result = fx.Tools.Read("docs/readme.md"); // write allowlist must not restrict Read
        Assert.Contains("1\thello", result);
    }

    [Fact]
    public void AllowlistSurvivesReload()
    {
        using var fx = new ToolsFixture();
        fx.Config.SetWriteAllowlist(["src/**"]);
        fx.Config.EnsureLoadedAsync().GetAwaiter().GetResult(); // already loaded: no-op, but the setter saved

        Assert.StartsWith("Created", fx.Tools.Write("src/a.cs", "x"));
        Assert.StartsWith("Error: the Write/Edit allowlist", fx.Tools.Write("docs/readme.md", "x"));
    }
}
