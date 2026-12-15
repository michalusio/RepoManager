using Microsoft.Extensions.AI;
using RepoAgent.Agent;
using RepoAgent.Shared.Jev;
using Xunit;

namespace RepoAgent.Tests;

public class BuiltInToolsTests
{
    // ------------------------------------------------- sensitive files

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData("secrets/.env.prod")]
    [InlineData("id_rsa")]
    [InlineData("id_rsa.pub")]
    [InlineData("id_ed25519")]
    [InlineData("id_ed25519.pub")]
    [InlineData("server.pem")]
    [InlineData("server.key")]
    [InlineData("cert.pfx")]
    [InlineData("store.p12")]
    [InlineData("agent-settings.json")]
    [InlineData(".git/config")]
    [InlineData(".git/hooks/pre-commit")]
    public void SensitiveFilesAreRefused(string name)
    {
        using var fx = new ToolsFixture();
        var result = fx.Tools.Write(name, "data");
        Assert.Equal("Error: this file is protected (secrets or git internals) and cannot be accessed with this tool.", result);
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData(".env.sample")]
    public void EnvTemplateFilesAreAllowed(string name)
    {
        using var fx = new ToolsFixture();
        Assert.StartsWith("Created", fx.Tools.Write(name, "API_KEY=none"));
    }

    [Fact]
    public void SensitiveFileIsAlsoRefusedForRead()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("id_rsa", "PRIVATE");
        Assert.StartsWith("Error: this file is protected", fx.Tools.Read("id_rsa"));
    }

    // ------------------------------------------------- read-before-edit

    [Fact]
    public void EditFailsWhenFileWasNeverRead()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello world");
        var result = fx.Tools.Edit("a.txt", "hello", "goodbye");
        Assert.Equal("Error: Read this file first; existing files can only be changed after you have read them.", result);
    }

    [Fact]
    public void EditFailsAfterFileChangedSinceRead()
    {
        using var fx = new ToolsFixture();
        var file = fx.WriteFile("a.txt", "hello world");
        Assert.Contains("1\t", fx.Tools.Read("a.txt"));
        File.AppendAllText(file, "!");

        var result = fx.Tools.Edit("a.txt", "hello", "goodbye");
        Assert.Equal("Error: the file has changed since you last read it. Read it again.", result);
    }

    [Fact]
    public void ReadThenEditSucceeds()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello world");
        fx.Tools.Read("a.txt");

        var result = fx.Tools.Edit("a.txt", "hello", "goodbye");
        Assert.StartsWith("Edited a.txt (1 replacement).", result);
        Assert.Equal("goodbye world", File.ReadAllText(Path.Combine(fx.WorkDir, "a.txt")));
    }

    [Fact]
    public void WriteOfSameContentIsIdempotent()
    {
        using var fx = new ToolsFixture();
        fx.Tools.Write("a.txt", "content");
        var afterFirst = File.ReadAllBytes(Path.Combine(fx.WorkDir, "a.txt"));

        Assert.StartsWith("Overwrote", fx.Tools.Write("a.txt", "content"));
        Assert.Equal(afterFirst, File.ReadAllBytes(Path.Combine(fx.WorkDir, "a.txt")));
    }

    [Fact]
    public void WriteToNewFileSucceedsWithoutPriorRead()
    {
        using var fx = new ToolsFixture();
        Assert.StartsWith("Created a.txt", fx.Tools.Write("a.txt", "fresh"));
    }

    [Fact]
    public void WriteOverUnseenExistingContentFails()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "existing");
        Assert.Equal("Error: Read this file first; existing files can only be changed after you have read them.",
            fx.Tools.Write("a.txt", "replacement"));
    }

    // ------------------------------------------------- read limits

    [Fact]
    public void BinaryFileWithNulByteIsRejected()
    {
        using var fx = new ToolsFixture();
        File.WriteAllBytes(Path.Combine(fx.WorkDir, "bin.dat"), new byte[] { 65, 66, 0, 67 });
        Assert.Equal("Error: the file is binary or not UTF-8 text.", fx.Tools.Read("bin.dat"));
    }

    [Fact]
    public void IdenticalRepeatReadIsAStubUnlessForcedOrChanged()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "one\ntwo");
        Assert.Contains("one", fx.Tools.Read("a.txt"));
        Assert.Contains("unchanged since your last Read", fx.Tools.Read("a.txt"));
        Assert.Contains("one", fx.Tools.Read("a.txt", force: true));
        Assert.Contains("two", fx.Tools.Read("a.txt", offset: 2)); // a different range is not a repeat
        fx.WriteFile("a.txt", "one\nthree");
        Assert.Contains("three", fx.Tools.Read("a.txt", offset: 2));
    }

    [Fact]
    public void OutlineListsDeclarationsWithLineNumbers()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("c.cs", "namespace N;\npublic class C\n{\n    private int x;\n    public void Go(int a)\n    {\n        x = a;\n    }\n}");
        var r = fx.Tools.Read("c.cs", outline: true);
        Assert.Contains("1\tnamespace N;", r);
        Assert.Contains("2\tpublic class C", r);
        Assert.Contains("5\t    public void Go(int a)", r);
        Assert.DoesNotContain("x = a;", r);
    }

    [Fact]
    public void GrepFilesAndCountModes()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "foo\nfoo\nbar");
        fx.WriteFile("b.txt", "bar");
        Assert.Equal("a.txt", fx.Tools.Grep("foo", output_mode: "files").Trim());
        Assert.Equal("a.txt: 2", fx.Tools.Grep("foo", output_mode: "count").Trim());
    }

    [Fact]
    public void GlobTreeSummarizesFoldersWithCounts()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("top.txt", "x");
        fx.WriteFile("src/a/one.cs", "x");
        fx.WriteFile("src/a/two.cs", "x");
        fx.WriteFile("src/deep/er/er/f.cs", "x");
        var r = fx.Tools.Glob(tree: true, depth: 2).Replace("\r", "");
        Assert.Contains("top.txt", r);
        Assert.Contains("src/ (3 files)", r);
        Assert.Contains("a/ (2 files)", r);
        Assert.Contains("one.cs, two.cs", r);
        Assert.DoesNotContain("f.cs", r); // below the depth limit: only counted
    }

    [Fact]
    public void BatchedEditAppliesAllOrNothing()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("e.txt", "alpha\nbeta\ngamma");
        fx.Tools.Read("e.txt");
        var bad = fx.Tools.Edit("e.txt", edits: [new() { OldString = "alpha", NewString = "A" }, new() { OldString = "missing", NewString = "M" }]);
        Assert.Contains("edit 2 of 2", bad);
        Assert.Contains("alpha", fx.Tools.Read("e.txt", force: true));
        var ok = fx.Tools.Edit("e.txt", edits: [new() { OldString = "alpha", NewString = "A" }, new() { OldString = "gamma", NewString = "G" }]);
        Assert.Contains("2 replacements", ok);
        var r = fx.Tools.Read("e.txt", force: true);
        Assert.Contains("A\n", r.Replace("\r", ""));
        Assert.Contains("G", r);
    }

    [Fact]
    public void TruncationMessageAppearsPastMaxReadChars()
    {
        using var fx = new ToolsFixture();
        var line = new string('x', 40_000);
        fx.WriteFile("big.txt", line + "\n" + line + "\n" + line);

        var result = fx.Tools.Read("big.txt");
        Assert.Contains("[lines 1-1 of 3; call Read again with offset=2 for more]", result);
    }

    [Fact]
    public void OffsetPastEndIsAnError()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "one\ntwo");
        Assert.Equal("Error: offset 3 is past the end (2 lines).", fx.Tools.Read("a.txt", offset: 3));
    }

    // ------------------------------------------------- edit old_string semantics

    [Fact]
    public void EditWithNotFoundOldStringIsAnError()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello world");
        fx.Tools.Read("a.txt");
        Assert.StartsWith("Error: old_string was not found.", fx.Tools.Edit("a.txt", "absent", "x"));
    }

    [Fact]
    public void EditWithNonUniqueOldStringIsAnError()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "same and same");
        fx.Tools.Read("a.txt");
        Assert.StartsWith("Error: old_string matches 2 times.", fx.Tools.Edit("a.txt", "same", "other"));
    }

    [Fact]
    public void EditReplaceAllReplacesEveryOccurrence()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "same and same");
        fx.Tools.Read("a.txt");

        var result = fx.Tools.Edit("a.txt", "same", "other", replace_all: true);
        Assert.StartsWith("Edited a.txt (2 replacements).", result);
        Assert.Equal("other and other", File.ReadAllText(Path.Combine(fx.WorkDir, "a.txt")));
    }

    [Fact]
    public void EditWithEmptyOldStringIsAnError()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello");
        fx.Tools.Read("a.txt");
        Assert.Equal("Error: old_string is empty (use Write to create a file).", fx.Tools.Edit("a.txt", "", "x"));
    }

    [Fact]
    public void EditWithIdenticalStringsIsAnError()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello");
        fx.Tools.Read("a.txt");
        Assert.Equal("Error: old_string and new_string are identical.", fx.Tools.Edit("a.txt", "hello", "hello"));
    }

    // ------------------------------------------------- path confinement

    [Fact]
    public void DotDotEscapeIsRefused()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello");
        Assert.Equal("Error: the path is outside the working directory.", fx.Tools.Read("../a.txt"));
    }

    [Fact]
    public void AbsolutePathOutsideWorkingDirectoryIsRefused()
    {
        using var fx = new ToolsFixture();
        using var outside = new TempDir();
        var file = outside.WriteFile("o.txt", "outside");
        Assert.Equal("Error: the path is outside the working directory.", fx.Tools.Read(file));
    }

    [Fact]
    public void WithoutWorkingDirectoryEveryFileCallErrors()
    {
        using var content = new TempDir();
        var config = new AgentConfig(new TestHostEnvironment(content.Path), TestSupport.Opts());
        var tools = config.BuiltIn;

        const string noWd = "Error: no working directory is set. Ask the user to set one.";
        Assert.Equal(noWd, tools.Read("a.txt"));
        Assert.Equal(noWd, tools.Write("a.txt", "x"));
        Assert.Equal(noWd, tools.Glob("*.txt"));
        Assert.Equal(noWd, tools.Grep("x"));
    }

    [Fact]
    public void ReadOfDirectoryIsAnError()
    {
        using var fx = new ToolsFixture();
        Directory.CreateDirectory(Path.Combine(fx.WorkDir, "sub"));
        Assert.Equal("Error: that path is a directory (use Glob).", fx.Tools.Read("sub"));
    }

    // ------------------------------------------------- symlink escape

    [Fact]
    public void SymlinkPointingOutsideWorkingDirectoryIsRefused()
    {
        using var fx = new ToolsFixture();
        using var outside = new TempDir();
        var target = outside.WriteFile("o.txt", "outside");
        var link = Path.Combine(fx.WorkDir, "link.txt");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // symlink creation needs developer mode / admin on Windows; nothing to test here
        }

        Assert.Equal("Error: the path is outside the working directory.", fx.Tools.Read("link.txt"));
    }

    [Fact]
    public void SymlinkPointingInsideWorkingDirectoryIsFine()
    {
        using var fx = new ToolsFixture();
        var file = fx.WriteFile("a.txt", "inside");
        var link = Path.Combine(fx.WorkDir, "link.txt");
        try
        {
            File.CreateSymbolicLink(link, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // symlink creation needs developer mode / admin on Windows; nothing to test here
        }

        Assert.StartsWith("1\tinside", fx.Tools.Read("link.txt"));
    }

    // ------------------------------------------------- Run quoting

    [Fact]
    public async Task RunRoundTripsCommandWithEmbeddedQuotes()
    {
        using var fx = new ToolsFixture();
        // A single-quoted string containing both quote kinds; impossible to pass with naive -Command quoting.
        // Run uses PowerShell on Windows and sh elsewhere, so pick the shell-appropriate echo command.
        var cmd = OperatingSystem.IsWindows() ? "Write-Output 'he said \"hi\" to me'" : "echo 'he said \"hi\" to me'";
        var result = await fx.Tools.Run(cmd);
        Assert.Contains("he said \"hi\" to me", result);
    }

    [Fact]
    public async Task RunReportsExitCode()
    {
        using var fx = new ToolsFixture();
        var result = await fx.Tools.Run("exit 3");
        Assert.Contains("[exit code 3]", result);
    }

    // ------------------------------------------------- per-session behavior

    private static AgentSession Session(ChatHost host, AgentConfig config, string id, string title)
        => new(id, title, null, host, config, new NullChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());

    private sealed class NullChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public void OneSessionsReadDoesNotLetAnotherSessionEdit()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello world");
        var host = new ChatHost(fx.Config, new NullChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());

        var s1 = Session(host, fx.Config, "s1", "Alice");
        var s2 = Session(host, fx.Config, "s2", "Bob");

        SessionContext.Current = s1;
        fx.Tools.Read("a.txt");
        SessionContext.Current = s2;
        var result = fx.Tools.Edit("a.txt", "hello", "goodbye");
        SessionContext.Current = null;

        Assert.Equal("Error: Read this file first; existing files can only be changed after you have read them.", result);
    }

    [Fact]
    public void LeasedFileIsRefusedToAnotherSession()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello world");
        var host = new ChatHost(fx.Config, new NullChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());

        var s1 = Session(host, fx.Config, "s1", "Alice");
        var s2 = Session(host, fx.Config, "s2", "Bob");

        SessionContext.Current = s1;
        fx.Tools.Read("a.txt");
        Assert.StartsWith("Edited a.txt", fx.Tools.Edit("a.txt", "hello", "goodbye")); // acquires the lease

        SessionContext.Current = s2;
        fx.Tools.Read("a.txt");
        var result = fx.Tools.Edit("a.txt", "goodbye", "hello");
        SessionContext.Current = null;

        Assert.Contains("is being modified by another agent (\"Alice\")", result);
    }

    [Fact]
    public void ForgetReadsClearsOneSessionsHistory()
    {
        using var fx = new ToolsFixture();
        fx.WriteFile("a.txt", "hello world");
        var host = new ChatHost(fx.Config, new NullChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());
        var s1 = Session(host, fx.Config, "s1", "Alice");

        SessionContext.Current = s1;
        fx.Tools.Read("a.txt");
        fx.Tools.ForgetReads("s1");
        var result = fx.Tools.Edit("a.txt", "hello", "goodbye");
        SessionContext.Current = null;

        Assert.Equal("Error: Read this file first; existing files can only be changed after you have read them.", result);
    }
}
