using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxStatesTests
{
    [Theory]
    [InlineData(OutboxState.Pending, OutboxState.Sending)]
    [InlineData(OutboxState.Pending, OutboxState.Failed)]
    [InlineData(OutboxState.Pending, OutboxState.Suppressed)]
    [InlineData(OutboxState.Sending, OutboxState.Sent)]
    [InlineData(OutboxState.Sending, OutboxState.Delivered)]
    [InlineData(OutboxState.Sending, OutboxState.Failed)]
    [InlineData(OutboxState.Sending, OutboxState.Ambiguous)]
    [InlineData(OutboxState.Sending, OutboxState.Pending)]
    [InlineData(OutboxState.Sent, OutboxState.Delivered)]
    [InlineData(OutboxState.Sent, OutboxState.Failed)]
    [InlineData(OutboxState.Sent, OutboxState.Ambiguous)]
    [InlineData(OutboxState.Ambiguous, OutboxState.Delivered)]
    [InlineData(OutboxState.Ambiguous, OutboxState.Failed)]
    public void CanTransition_Legal_ReturnsTrue(OutboxState from, OutboxState to)
        => Assert.True(OutboxStates.CanTransition(from, to));

    [Theory]
    [InlineData(OutboxState.Pending, OutboxState.Delivered)]
    [InlineData(OutboxState.Sent, OutboxState.Pending)]
    [InlineData(OutboxState.Delivered, OutboxState.Pending)]
    [InlineData(OutboxState.Failed, OutboxState.Sending)]
    [InlineData(OutboxState.Suppressed, OutboxState.Sending)]
    [InlineData(OutboxState.Ambiguous, OutboxState.Pending)]
    public void EnsureTransition_Illegal_Throws(OutboxState from, OutboxState to)
        => Assert.Throws<InvalidOperationException>(() => OutboxStates.EnsureTransition(from, to));

    [Fact]
    public void WireNames_RoundTrip()
    {
        foreach (var state in Enum.GetValues<OutboxState>())
        {
            Assert.Equal(state, OutboxStates.Parse(state.ToWire()));
        }

        foreach (var kind in Enum.GetValues<OutboundKind>())
        {
            Assert.Equal(kind, OutboundKinds.Parse(kind.ToWire()));
        }

        Assert.Equal("task_record", OutboundKind.TaskRecord.ToWire());
        Assert.StartsWith("ob_", EventIds.NewOutboxId(), StringComparison.Ordinal);
    }

    [Fact]
    public void BackoffFor_DefaultsAndClampsToLastStep()
    {
        var options = new OutboxOptions();
        Assert.Equal(TimeSpan.FromSeconds(2), options.BackoffFor(1));
        Assert.Equal(TimeSpan.FromSeconds(30), options.BackoffFor(9));
        Assert.Equal(TimeSpan.FromSeconds(7), new OutboxOptions { RetryBackoffSeconds = [7] }.BackoffFor(2));
    }
}
