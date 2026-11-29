using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class StateSnapshotBuilderTests
{
    private static StateSnapshotBuilder Builder(StateSnapshotConfig config, params IStateProjection[] projections) =>
        new(projections, StateTestKit.Options(config), new FakeTimeProvider(StateTestKit.Now), NullLogger<StateSnapshotBuilder>.Instance);

    [Fact]
    public async Task BuildAsync_RendersSectionsInAscendingOrder()
    {
        var builder = Builder(new StateSnapshotConfig(), new Fixed("b", 30, "two"), new Fixed("a", 10, "one"));

        var snapshot = await builder.BuildAsync(StateTestKit.Context(), CancellationToken.None);

        Assert.Equal(["a", "b"], snapshot.Sections.Select(s => s.Name));
        Assert.Equal(StateTestKit.Now, snapshot.AsOf);
    }

    [Fact]
    public async Task BuildAsync_OverMaxChars_DropsHighestOrderSectionsFirst()
    {
        var body = new string('x', 20);
        var builder = Builder(
            new StateSnapshotConfig { MaxChars = 60 },
            new Fixed("a", 10, body), new Fixed("b", 20, body), new Fixed("c", 30, body));

        var snapshot = await builder.BuildAsync(StateTestKit.Context(), CancellationToken.None);

        Assert.Equal(["a", "b"], snapshot.Sections.Select(s => s.Name));
        Assert.Equal(1, snapshot.OmittedSections);
    }

    [Fact]
    public async Task BuildAsync_ProjectionThrows_IsOmittedAndCounted()
    {
        var builder = Builder(new StateSnapshotConfig(), new Fixed("a", 10, "one"), new Throwing(), new Fixed("b", 20, "two"));

        var snapshot = await builder.BuildAsync(StateTestKit.Context(), CancellationToken.None);

        Assert.Equal(["a", "b"], snapshot.Sections.Select(s => s.Name));
        Assert.Equal(1, snapshot.FailedProjections);
    }

    [Fact]
    public async Task BuildAsync_NothingToSay_SkipsTheSection()
    {
        var builder = Builder(new StateSnapshotConfig(), new Fixed("a", 10, "one"), new Fixed("empty", 20, null));

        var snapshot = await builder.BuildAsync(StateTestKit.Context(), CancellationToken.None);

        Assert.Equal(["a"], snapshot.Sections.Select(s => s.Name));
    }

    private sealed class Fixed(string name, int order, string? body) : IStateProjection
    {
        public string Name => name;

        public int Order => order;

        public int BudgetChars => 1000;

        public ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken) =>
            ValueTask.FromResult(body is null ? null : new StateSection(name, body, 0));
    }

    private sealed class Throwing : IStateProjection
    {
        public string Name => "broken";

        public int Order => 15;

        public int BudgetChars => 100;

        public ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("boom");
    }
}
