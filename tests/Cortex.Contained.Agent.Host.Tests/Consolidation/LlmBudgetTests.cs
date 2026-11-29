using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class LlmBudgetTests
{
    private static readonly Dictionary<string, int> Caps = new(StringComparer.Ordinal) { ["a"] = 2, ["b"] = 5 };

    [Fact]
    public void StepCap_StopsThatStepOnly()
    {
        var budget = new LlmBudget(10, 1000, Caps);

        Assert.True(budget.TryTake("a", 1));
        Assert.True(budget.TryTake("a", 1));
        Assert.False(budget.TryTake("a", 1));
        Assert.True(budget.TryTake("b", 1));
        Assert.Equal(2, budget.Used("a"));
    }

    [Fact]
    public void NightCap_StopsEveryStep()
    {
        var budget = new LlmBudget(3, 1000, Caps);

        Assert.True(budget.TryTake("a", 1));
        Assert.True(budget.TryTake("a", 1));
        Assert.True(budget.TryTake("b", 1));
        Assert.False(budget.TryTake("b", 1));
        Assert.Equal(0, budget.Remaining("b"));
    }

    [Fact]
    public void InputChars_AreCappedPerNight()
    {
        var budget = new LlmBudget(10, 100, Caps);

        Assert.True(budget.TryTake("b", 60));
        Assert.False(budget.TryTake("b", 50));
        Assert.True(budget.TryTake("b", 40));
    }

    [Fact]
    public void StepWithoutACap_CannotCall()
    {
        Assert.False(new LlmBudget(10, 1000, Caps).TryTake(ConsolidationSteps.Hooks, 1));
    }

    [Fact]
    public void AlreadyUsedCalls_AreRestored()
    {
        var budget = new LlmBudget(10, 1000, Caps, new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 2 });

        Assert.False(budget.TryTake("a", 1));
        Assert.Equal(5, budget.Remaining("b"));
        Assert.Equal(2, budget.Used("a"));
    }

    [Fact]
    public void For_UsesTheOptionsCaps()
    {
        var budget = LlmBudget.For(new ConsolidationOptions { MaxLlmCalls = 1 });

        Assert.Equal(1, budget.Remaining(ConsolidationSteps.Hygiene));
    }
}
