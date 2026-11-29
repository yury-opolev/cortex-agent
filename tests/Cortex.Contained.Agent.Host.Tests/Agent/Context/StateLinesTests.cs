using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class StateLinesTests
{
    [Fact]
    public void Fit_AllLinesFit_HasNoSuffix()
    {
        var (body, omitted) = StateLines.Fit(["a", "b"], 100, 8);

        Assert.Equal("a\nb", body);
        Assert.Equal(0, omitted);
    }

    [Fact]
    public void Fit_OverMaxItems_AppendsMoreCount()
    {
        var (body, omitted) = StateLines.Fit(["a", "b", "c"], 100, 1);

        Assert.Equal("a\n(+2 more)", body);
        Assert.Equal(2, omitted);
    }

    [Fact]
    public void Fit_OverBudget_KeepsWholeLinesOnly()
    {
        var x = new string('x', 30);

        var (body, omitted) = StateLines.Fit([x, new string('y', 30), new string('z', 30)], 70, 8);

        Assert.Equal(x + "\n(+2 more)", body);
        Assert.Equal(2, omitted);
    }
}
