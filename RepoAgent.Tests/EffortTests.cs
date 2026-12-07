using Microsoft.Extensions.AI;
using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary><see cref="AgentConfig.Effort"/>: persistence and the <see cref="ReasoningOptions"/> mapping in the run loop.</summary>
public class EffortTests
{
    [Fact]
    public void EffortDefaultsToDefault()
    {
        using var fx = new ToolsFixture();
        Assert.Equal(Effort.Default, fx.Config.Effort);
    }

    [Fact]
    public async Task EffortRoundTripsThroughSaveAndEnsureLoaded()
    {
        using var content = new TempDir();
        foreach (var effort in Enum.GetValues<Effort>())
        {
            var first = new AgentConfig(new TestHostEnvironment(content.Path), TestSupport.Opts());
            first.Effort = effort;
            first.Save();

            var second = new AgentConfig(new TestHostEnvironment(content.Path), TestSupport.Opts());
            await second.EnsureLoadedAsync();
            Assert.Equal(effort, second.Effort);
        }
    }

    [Fact]
    public async Task WithNoSettingsFileEffortStaysDefault()
    {
        using var content = new TempDir();
        var config = new AgentConfig(new TestHostEnvironment(content.Path), TestSupport.Opts());
        await config.EnsureLoadedAsync();
        Assert.Equal(Effort.Default, config.Effort);
    }

    [Theory]
    [InlineData(Effort.None, ReasoningEffort.None)]
    [InlineData(Effort.Low, ReasoningEffort.Low)]
    [InlineData(Effort.Medium, ReasoningEffort.Medium)]
    [InlineData(Effort.High, ReasoningEffort.High)]
    [InlineData(Effort.ExtraHigh, ReasoningEffort.ExtraHigh)]
    public void NonDefaultEffortMapsToReasoningEffortAndSummary(Effort effort, ReasoningEffort expected)
    {
        using var h = new SessionHarness();
        // The run's own EnsureLoadedAsync re-reads agent-settings.json, so only the value the app persists
        // (PromptTab: set + Save) reaches the model request. That's what this mapping test exercises.
        h.Config.Effort = effort;
        h.Config.Save();
        h.Client.Enqueue(Updates.Text("done"));
        h.Send("hi");

        var options = Assert.Single(h.Client.Requests).Options;
        Assert.NotNull(options?.Reasoning);
        Assert.Equal(expected, options!.Reasoning!.Effort);
        Assert.Equal(ReasoningOutput.Summary, options.Reasoning.Output);
    }

    [Fact]
    public void DefaultEffortSendsNoReasoningOptions()
    {
        using var h = new SessionHarness();
        h.Config.Effort = Effort.Default;
        h.Client.Enqueue(Updates.Text("done"));
        h.Send("hi");

        Assert.Null(Assert.Single(h.Client.Requests).Options?.Reasoning);
    }

    // The Save-side (Effort + Save reaches the run) is covered by NonDefaultEffortMapsToReasoningEffortAndSummary.
    // Fixed: the Effort setter persists the value itself (like Model), so a run that reloads the settings sees
    // a change even without an explicit Save() (known bug 2 in the test plan).
    [Fact]
    public void ChangedEffortAppliesToTheRunWithoutAnExplicitSave()
    {
        using var h = new SessionHarness();
        h.Config.Effort = Effort.High;
        h.Client.Enqueue(Updates.Text("done"));
        h.Send("hi");

        Assert.NotNull(Assert.Single(h.Client.Requests).Options?.Reasoning);
    }
}