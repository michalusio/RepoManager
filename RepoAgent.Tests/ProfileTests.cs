using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>Profiles: list/add/rename/delete, legacy migration to Default, per-session profile selection and persistence.</summary>
public class ProfileTests
{
    private sealed class Cfg : IDisposable
    {
        private readonly TempDir _content = new();
        public AgentConfig Config { get; }
        public string ContentRoot => _content.Path;
        public string SettingsPath => System.IO.Path.Combine(_content.Path, "agent-settings.json");

        public Cfg() => Config = new AgentConfig(new TestHostEnvironment(_content.Path), TestSupport.Opts());

        public void Dispose()
        {
            Config.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _content.Dispose();
        }
    }

    // ------------------------------------------------- defaults / migration

    [Fact]
    public async Task WithoutSettingsFileASingleDefaultProfileExists()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();

        var p = Assert.Single(c.Config.Profiles);
        Assert.Equal("Default", p.Name);
        Assert.Equal(Effort.Default, p.Effort);
        Assert.Empty(p.Servers);
    }

    [Fact]
    public async Task LegacySettingsMigrateToDefaultProfile()
    {
        using var c = new Cfg();
        File.WriteAllText(c.SettingsPath, """
            { "SystemPrompt": "my prompt", "Effort": 4, "Model": "m2", "Servers": [], "BuiltInModes": { "Run": 1 }, "ReadAllowlist": ["src/**"] }
            """);
        await c.Config.EnsureLoadedAsync();

        var p = Assert.Single(c.Config.Profiles);
        Assert.Equal("Default", p.Name);
        Assert.Equal("my prompt", p.SystemPrompt);
        Assert.Equal(Effort.High, p.Effort);
        Assert.Equal("m2", p.Model);
        Assert.Equal(ToolMode.Ask, p.BuiltInModes["Run"]);
        Assert.Equal(new[] { "src/**" }, p.ReadAllowlist);
    }

    [Fact]
    public async Task ProfilesRoundTripThroughSaveAndReload()
    {
        using var content = new TempDir();
        var first = new AgentConfig(new TestHostEnvironment(content.Path), TestSupport.Opts());
        Assert.Null(first.AddProfile("Work"));
        first.SystemPrompt = "work prompt";
        first.Effort = Effort.High;
        first.SetBuiltInMode("Run", ToolMode.Disabled);
        first.SetReadAllowlist(["src/**"]);

        var second = new AgentConfig(new TestHostEnvironment(content.Path), TestSupport.Opts());
        await second.EnsureLoadedAsync();
        Assert.Equal(["Default", "Work"], second.Profiles.Select(p => p.Name).OrderBy(n => n).ToArray());
        var work = second.Profiles.Single(p => p.Name == "Work");
        Assert.Equal("work prompt", work.SystemPrompt);
        Assert.Equal(Effort.High, work.Effort);
        Assert.Equal(ToolMode.Disabled, work.BuiltInModes["Run"]);
        Assert.Equal(new[] { "src/**" }, work.ReadAllowlist);
        // The other profile is untouched.
        Assert.Equal(Effort.Default, second.Profiles.Single(p => p.Name == "Default").Effort);
    }

    // ------------------------------------------------- add / rename / delete

    [Fact]
    public async Task AddProfileRejectsBlanksAndDuplicates()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();

        Assert.NotNull(c.Config.AddProfile("  "));
        Assert.NotNull(c.Config.AddProfile("Default"));
        Assert.Null(c.Config.AddProfile("Work"));
        Assert.Equal(2, c.Config.Profiles.Count);
    }

    [Fact]
    public async Task RenameProfileMovesTheTabSelectionAndIsVisibleAfterReload()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();
        Assert.Null(c.Config.AddProfile("Work"));
        c.Config.EditedProfile = "Work";

        Assert.Null(c.Config.RenameProfile("Work", "Deep"));
        Assert.Equal("Deep", c.Config.EditedProfile);
        Assert.Equal(["Deep", "Default"], c.Config.Profiles.Select(p => p.Name).OrderBy(n => n).ToArray());

        var reloaded = new AgentConfig(new TestHostEnvironment(c.ContentRoot), TestSupport.Opts());
        await reloaded.EnsureLoadedAsync();
        Assert.Equal(["Deep", "Default"], reloaded.Profiles.Select(p => p.Name).OrderBy(n => n).ToArray());
    }

    [Fact]
    public async Task DeleteProfileFallsBackAndRefusesTheLastOne()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();
        Assert.Null(c.Config.AddProfile("Work"));
        c.Config.EditedProfile = "Work";

        Assert.Null(c.Config.RemoveProfile("Work"));
        Assert.Equal("Default", c.Config.EditedProfile);
        Assert.NotNull(c.Config.RemoveProfile("Default")); // the last one stays
    }

    // ------------------------------------------------- per-session settings

    private static AgentSession Session(ChatHost host, AgentConfig config, string profile)
    {
        var opts = TestSupport.Opts();
        var s = new AgentSession("p-" + Guid.NewGuid().ToString("N")[..8], "P", null, host, config,
            new ScriptedChatClient(), new TokenCounter(opts), opts);
        s.ProfileName = profile;
        return s;
    }

    [Fact]
    public async Task EffortAndModelComeFromTheSessionProfile()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();
        Assert.Null(c.Config.AddProfile("Work"));
        c.Config.EditedProfile = "Work";
        c.Config.Effort = Effort.High;
        c.Config.Model = "work-model";
        c.Config.SystemPrompt = "work prompt";
        c.Config.EditedProfile = "Default";

        var host = new ChatHost(c.Config, new ScriptedChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());
        var s = Session(host, c.Config, "Work");

        Assert.Equal(Effort.High, c.Config.EffortFor(s));
        Assert.Equal("work-model", c.Config.ActiveModelFor(s));
        Assert.Contains("work prompt", c.Config.FullSystemPromptFor(s));
        // The edited profile (Default) is not what the session sees.
        Assert.DoesNotContain("work prompt", c.Config.FullSystemPromptFor(null));
    }

    [Fact]
    public async Task UnknownSessionProfileFallsBackToDefault()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();
        var host = new ChatHost(c.Config, new ScriptedChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());

        Assert.Equal(Effort.Default, c.Config.EffortFor(Session(host, c.Config, "no-such-profile")));
    }

    [Fact]
    public async Task BuiltInModesAndAllowlistsArePerProfile()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();
        Assert.Null(c.Config.AddProfile("Locked"));
        c.Config.EditedProfile = "Locked";
        c.Config.SetBuiltInMode("Run", ToolMode.Disabled);
        c.Config.SetWriteAllowlist(["docs/**"]);
        c.Config.EditedProfile = "Default";

        var host = new ChatHost(c.Config, new ScriptedChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());
        var s = Session(host, c.Config, "Locked");

        Assert.Equal(ToolMode.Disabled, c.Config.BuiltInModeFor(s, "Run"));
        Assert.Equal(new[] { "docs/**" }, c.Config.WriteAllowlistFor(s));
        // Default is untouched.
        Assert.NotEqual(ToolMode.Disabled, c.Config.BuiltInModeFor(null, "Run"));
        Assert.Empty(c.Config.WriteAllowlistFor(null));
    }

    [Fact]
    public async Task RenamingAProfileIsFollowedByItsSessions()
    {
        using var c = new Cfg();
        await c.Config.EnsureLoadedAsync();
        Assert.Null(c.Config.AddProfile("Work"));
        // Through the host like the app does: Init subscribes to ProfileRenamed and owns the sessions.
        var host = new ChatHost(c.Config, new ScriptedChatClient(), new TokenCounter(TestSupport.Opts()), TestSupport.Opts());
        host.Init();
        var s = host.Chats[0];
        host.SetProfile(s.Id, "Work");
        Assert.Equal("Work", s.ProfileName);

        Assert.Null(c.Config.RenameProfile("Work", "Deep"));
        Assert.Equal("Deep", s.ProfileName);
    }
}
