using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyProducerTests
{
    [Fact]
    public void For_ScheduledTaskRun_KeysByTaskId()
    {
        var producer = NotifyProducer.For(AuthorKinds.ScheduledTask, "t1", "scheduled task t1 (\"weather\")", OutboundKind.Proactive, followupSourceId: null);

        Assert.Equal("task:t1", producer.Key);
        Assert.Equal("t1", producer.TaskId);
        Assert.Equal(AuthorKinds.ScheduledTask, producer.Kind);
        Assert.Equal("scheduled task t1 (\"weather\")", producer.Label);
    }

    [Fact]
    public void For_Timer_OneKeyForAllTimers()
    {
        var producer = NotifyProducer.For(AuthorKinds.Timer, null, "timer x1 (\"gym\"), set 90s earlier", OutboundKind.Proactive, followupSourceId: null);

        Assert.Equal(NotifyProducer.TimerKey, producer.Key);
        Assert.Null(producer.TaskId);
    }

    [Fact]
    public void For_Followup_KeysBySubagentTask()
    {
        var producer = NotifyProducer.For(AuthorKinds.Main, null, "completion of subagent s9", OutboundKind.Followup, "s9");

        Assert.Equal("producer:subagent:s9", producer.Key);
        Assert.Equal(AuthorKinds.Subagent, producer.Kind);
    }

    [Theory]
    [InlineData(AuthorKinds.Main)]
    [InlineData(AuthorKinds.System)]
    [InlineData(null)]
    public void For_MainOrSystem_IsMain(string? authorKind)
    {
        Assert.Equal(NotifyProducer.MainKey, NotifyProducer.For(authorKind, null, null, OutboundKind.Proactive, followupSourceId: null).Key);
    }

    [Theory]
    [InlineData("followup:s9", "s9")]
    [InlineData("proactive:run_1:0:call_1", null)]
    [InlineData("followup:", null)]
    public void FollowupSource_ParsesTheFollowupKey(string key, string? expected)
    {
        Assert.Equal(expected, NotifyProducer.FollowupSource(key));
    }
}
