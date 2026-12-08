using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>The shared work plan object behind the Plan tool.</summary>
public class WorkPlanTests
{
    [Fact]
    public void ActionsMutateAndListThePlan()
    {
        var p = new WorkPlan();
        Assert.Equal("(the plan is empty)", p.Run("list", null, null));

        var r = p.Run("add", "write the code", null);
        Assert.Equal("Added #1: write the code", r);
        Assert.Equal("Added #2: write tests", p.Run("add", "write tests", null));

        Assert.Contains("#1 write the code", p.Run("list", null, null));

        Assert.Equal("Started #1: write the code", p.Run("start", null, 1));
        Assert.Equal("Finished #1: write the code", p.Run("finish", null, 1));
        Assert.Equal("Updated #2: write more tests", p.Run("update", "write more tests", 2));
        Assert.Equal("Removed #2.", p.Run("remove", null, 2));

        Assert.Equal("[x] #1 write the code", p.Run("list", null, null));
        var items = p.Items;
        Assert.Single(items);
        Assert.Equal(PlanItemStatus.Done, items[0].Status);
    }

    [Fact]
    public void BadInputIsAnErrorAndKeepsThePlanUnchanged()
    {
        var p = new WorkPlan();
        p.Run("add", "item", null);

        Assert.StartsWith("Error:", p.Run("frobnicate", null, null));
        Assert.StartsWith("Error:", p.Run("add", "  ", null));
        Assert.StartsWith("Error:", p.Run("start", null, null));
        Assert.StartsWith("Error:", p.Run("finish", null, 99));
        Assert.StartsWith("Error:", p.Run("update", null, 1));
        Assert.Single(p.Items);
    }

    [Fact]
    public void ChangedFiresOnMutationsOnly()
    {
        var p = new WorkPlan();
        var n = 0;
        p.Changed += () => n++;

        p.Run("list", null, null);
        Assert.Equal(0, n);
        p.Run("add", "x", null);
        Assert.Equal(1, n);
        p.Run("start", null, 1);
        Assert.Equal(2, n);
        p.Run("add", "  ", null);
        Assert.Equal(2, n); // errors don't count
    }
}