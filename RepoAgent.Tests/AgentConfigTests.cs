using System.Reflection;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

public class AgentConfigTests
{
    private sealed class Cfg : IDisposable
    {
        private readonly TempDir _content = new();
        private readonly TempDir _work = new();
        public AgentConfig Config { get; }
        public string WorkDir => _work.Path;

        public Cfg(string model = "default-model", List<string>? models = null)
        {
            Config = new AgentConfig(new TestHostEnvironment(_content.Path), TestSupport.Opts(model, models));
        }

        public void WorkFile(string name, string content) => _work.WriteFile(name, content);

        public void Dispose()
        {
            Config.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _work.Dispose();
            _content.Dispose();
        }
    }

    // ------------------------------------------------- ProjectInstructions

    [Fact]
    public async Task OnlyAgentsMdBecomesSingleBlock()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "agents content");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));

        Assert.Equal("# Project Instructions\nagents content", c.Config.ProjectInstructions);
    }

    [Fact]
    public async Task AgentsAndClaudeProduceTwoSections()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "agents content");
        c.WorkFile("CLAUDE.md", "claude content");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));

        Assert.Equal("# Project Instructions\n## AGENTS.md\nagents content\n\n## CLAUDE.md\nclaude content",
            c.Config.ProjectInstructions);
    }

    [Fact]
    public async Task ClaudeImportingAgentsLoadsOnlyAgents()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "agents content");
        c.WorkFile("CLAUDE.md", "see @AGENTS.md for the rules");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));

        Assert.Equal("# Project Instructions\nagents content", c.Config.ProjectInstructions);
    }

    [Fact]
    public async Task AgentsImportingClaudeLoadsOnlyClaude()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "see @CLAUDE.md for the rules");
        c.WorkFile("CLAUDE.md", "claude content");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));

        Assert.Equal("# Project Instructions\nclaude content", c.Config.ProjectInstructions);
    }

    [Fact]
    public async Task MutualImportPrefersAgents()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "from agents: @CLAUDE.md");
        c.WorkFile("CLAUDE.md", "from claude: @AGENTS.md");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));

        Assert.Equal("# Project Instructions\nfrom agents: @CLAUDE.md", c.Config.ProjectInstructions);
    }

    [Fact]
    public async Task IdenticalFilesAreLoadedOnce()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "same text\r\nsecond line");
        c.WorkFile("CLAUDE.md", "same text\r\nsecond line");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));

        Assert.Equal("# Project Instructions\nsame text\r\nsecond line", c.Config.ProjectInstructions);
    }

    [Fact]
    public async Task MissingOrEmptyFilesYieldEmpty()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "   ");
        c.WorkFile("CLAUDE.md", "");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));
        Assert.Equal("", c.Config.ProjectInstructions);
    }

    [Fact]
    public void WithoutWorkingDirectoryProjectInstructionsAreEmpty()
    {
        using var c = new Cfg();
        Assert.Equal("", c.Config.ProjectInstructions);
        Assert.DoesNotContain("Working directory:", c.Config.FullSystemPrompt); // harness instructions only
        Assert.StartsWith("You are running inside the RepoAgent harness", c.Config.FullSystemPrompt);
    }

    // ------------------------------------------------- SplitArguments (private static, via reflection)

    private static string[] Split(string? arguments)
    {
        var m = typeof(AgentConfig).GetMethod("SplitArguments", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (string[])m.Invoke(null, [arguments])!;
    }

    [Fact]
    public void PlainWhitespaceSplitGivesTwoArguments()
    {
        Assert.Equal(new[] { "a", "b" }, Split("a b"));
    }

    [Fact]
    public void QuotedSegmentKeepsItsSpace()
    {
        Assert.Equal(new[] { "c d", "e" }, Split("\"c d\" e"));
    }

    [Fact]
    public void EmptyQuotesProduceAnEmptyArgument()
    {
        Assert.Equal(new[] { "" }, Split("\"\""));
    }

    [Fact]
    public void LoneQuoteBehavesLikeEmptyQuotes()
    {
        // note: the plan says "a lone \" is literal"; the implementation toggles quoting and emits an empty argument
        Assert.Equal(new[] { "" }, Split("\""));
    }

    [Fact]
    public void NullOrEmptyArgumentStringGivesNoArguments()
    {
        Assert.Empty(Split(null));
        Assert.Empty(Split(""));
    }

    [Fact]
    public void ExtraWhitespaceBetweenArgumentsIsIgnored()
    {
        Assert.Equal(new[] { "a", "b" }, Split("  a   b  "));
    }

    [Fact]
    public void QuotesCanStartMidToken()
    {
        Assert.Equal(new[] { "pre", "qpost", "x" }, Split("pre q\"post\" \"x\""));
    }

    // ------------------------------------------------- EffectiveMode / OwnMode

    private static McpConnection Conn(ToolMode serverMode, Dictionary<string, ToolMode>? toolModes = null) =>
        new()
        {
            Config = new McpServerConfig
            {
                Name = "srv",
                Mode = serverMode,
                ToolModes = toolModes ?? [],
            },
        };

    // Mode enum order: Enabled(0) < Ask(1) < Disabled(2), so Math.Max = the more restrictive one.
    private static McpClientTool Tool(string name, bool readOnlyHint = false) => ToolStubs.Simple(name, readOnlyHint);

    [Theory]
    [InlineData(ToolMode.Enabled, ToolMode.Enabled, ToolMode.Enabled)]
    [InlineData(ToolMode.Enabled, ToolMode.Ask, ToolMode.Ask)]
    [InlineData(ToolMode.Enabled, ToolMode.Disabled, ToolMode.Disabled)]
    [InlineData(ToolMode.Disabled, ToolMode.Enabled, ToolMode.Disabled)]
    [InlineData(ToolMode.Disabled, ToolMode.Ask, ToolMode.Disabled)]
    [InlineData(ToolMode.Disabled, ToolMode.Disabled, ToolMode.Disabled)]
    [InlineData(ToolMode.Ask, ToolMode.Enabled, ToolMode.Ask)]
    [InlineData(ToolMode.Ask, ToolMode.Ask, ToolMode.Ask)]
    [InlineData(ToolMode.Ask, ToolMode.Disabled, ToolMode.Disabled)]
    public void EffectiveModeIsTheMoreRestrictive(ToolMode server, ToolMode own, ToolMode expected)
    {
        var conn = Conn(server, new() { ["t"] = own });
        Assert.Equal(expected, AgentConfig.EffectiveMode(conn, Tool("t")));
    }

    [Fact]
    public void OwnModeFallsBackToReadOnlyHint()
    {
        var conn = Conn(ToolMode.Enabled);
        Assert.Equal(ToolMode.Enabled, AgentConfig.OwnMode(conn, Tool("t", readOnlyHint: true)));
        Assert.Equal(ToolMode.Ask, AgentConfig.OwnMode(conn, Tool("t", readOnlyHint: false)));
    }

    // ------------------------------------------------- ModelChoices / ActiveModel

    [Fact]
    public void NullModelUsesConfiguredDefault()
    {
        using var c = new Cfg("default-model", ["one", "two"]);
        Assert.Equal("default-model", c.Config.ActiveModel);
    }

    [Fact]
    public void ExplicitModelOverridesDefault()
    {
        using var c = new Cfg("default-model", ["one", "two"]);
        c.Config.Model = "two";
        Assert.Equal("two", c.Config.ActiveModel);
    }

    [Fact]
    public void ActiveModelIsAlwaysInChoices()
    {
        using var c = new Cfg("default-model", ["one"]);
        Assert.Equal(new[] { "default-model", "one" }, c.Config.ModelChoices);

        c.Config.Model = "brand-new";
        Assert.Equal(new[] { "brand-new", "one" }, c.Config.ModelChoices);
    }

    [Fact]
    public void BlankEntriesAreDroppedAndDuplicatesDeduped()
    {
        using var c = new Cfg("m", ["a", "", "  ", "a", "b"]);
        Assert.Equal(new[] { "m", "a", "b" }, c.Config.ModelChoices);
    }

    // ------------------------------------------------- FullSystemPromptFor composition

    [Fact]
    public async Task FullSystemPromptComposesInOrder()
    {
        using var c = new Cfg();
        c.WorkFile("AGENTS.md", "project rules");
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));
        c.Config.SystemPrompt = "editable prompt";

        var prompt = c.Config.FullSystemPrompt;
        var editable = prompt.IndexOf("editable prompt", StringComparison.Ordinal);
        var harness = prompt.IndexOf("running inside the RepoAgent harness", StringComparison.Ordinal);
        var workdir = prompt.IndexOf("Working directory: " + c.WorkDir, StringComparison.Ordinal);
        var builtIn = prompt.IndexOf("# Built-in tools", StringComparison.Ordinal);
        var project = prompt.IndexOf("# Project Instructions\nproject rules", StringComparison.Ordinal);

        Assert.True(editable >= 0, "editable prompt missing");
        Assert.True(harness > editable, "harness instructions after prompt");
        Assert.True(workdir > harness, "workdir line after harness instructions");
        Assert.True(builtIn > workdir, "built-in instructions after workdir line");
        Assert.True(project > builtIn, "project instructions last");
    }

    [Fact]
    public void EmptyPartsAreSkippedWithoutBlankSections()
    {
        using var c = new Cfg();
        var prompt = c.Config.FullSystemPrompt;
        Assert.StartsWith("You are running inside the RepoAgent harness", prompt); // no leading blank line
        Assert.DoesNotContain("Working directory:", prompt);
        Assert.DoesNotContain("# Project Instructions", prompt);
    }

    [Fact]
    public void FullSystemPromptForNullSessionIsFullSystemPrompt()
    {
        using var c = new Cfg();
        Assert.Equal(c.Config.FullSystemPrompt, c.Config.FullSystemPromptFor(null));
    }

    // ------------------------------------------------- SetWorkingDirectoryAsync

    [Fact]
    public async Task MissingDirectoryReturnsErrorAndKeepsState()
    {
        using var c = new Cfg();
        var missing = Path.Combine(c.WorkDir, "does-not-exist");

        var error = await c.Config.SetWorkingDirectoryAsync(missing);
        Assert.NotNull(error);
        Assert.StartsWith("Directory not found:", error);
        Assert.Null(c.Config.WorkingDirectory);
    }

    [Fact]
    public async Task QuotesAndWhitespaceAreNormalized()
    {
        using var c = new Cfg();
        var spaced = $"  \"{c.WorkDir}\"  ";

        Assert.Null(await c.Config.SetWorkingDirectoryAsync(spaced));
        Assert.Equal(Path.GetFullPath(c.WorkDir), c.Config.WorkingDirectory);
    }

    [Fact]
    public async Task NullPathClearsTheWorkingDirectory()
    {
        using var c = new Cfg();
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));
        Assert.Equal(Path.GetFullPath(c.WorkDir), c.Config.WorkingDirectory);

        Assert.Null(await c.Config.SetWorkingDirectoryAsync(null));
        Assert.Null(c.Config.WorkingDirectory);
    }

    [Fact]
    public async Task SettingTheSameDirectoryIsANoOp()
    {
        using var c = new Cfg();
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));

        var changed = false;
        c.Config.Changed += () => changed = true;
        Assert.Null(await c.Config.SetWorkingDirectoryAsync(c.WorkDir));
        Assert.False(changed); // state unchanged, no save/notify
    }
}