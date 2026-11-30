using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class RefTrustResolverTests
{
    private readonly IMessageSourceLookup messages = Substitute.For<IMessageSourceLookup>();
    private readonly IEventLog events = Substitute.For<IEventLog>();

    public RefTrustResolverTests()
    {
        var at = ConsolidationTestKit.Local(29, 9);
        this.messages.GetSourceInfoAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<long, MessageSourceInfo>
        {
            [1] = new(1, "user", "webchat-default", at) { Category = MessageCategory.Normal },
            [2] = new(2, "assistant", "webchat-default", at) { Category = MessageCategory.Normal },
            [4] = new(4, "user", "webchat-default", at) { Category = MessageCategory.Internal },
            [5] = new(5, "user", "webchat-default", at) { Category = MessageCategory.External },
        });
        this.Event("ev_mcp", EventTypes.ToolResult, "mcp__mail__read");
        this.Event("ev_file", EventTypes.ToolResult, "file_read");
        this.Event("ev_clock", EventTypes.ToolResult, "date_time");
        this.Event("ev_outcome", EventTypes.ReplyOutcome, null);
        this.Event("ev_applied", EventTypes.RuleApplied, null);
        this.Event("ev_invalidated", EventTypes.MemoryInvalidated, null);
        this.Event("ev_notify", EventTypes.NotifySuppressed, null);
    }

    private void Event(string id, string type, string? tool)
    {
        var payload = tool is null ? new JsonObject() : new JsonObject { ["tool"] = tool };
        this.events.GetAsync(id, Arg.Any<CancellationToken>())
            .Returns(new EventRecord(1, id, ConsolidationTestKit.Local(29, 9), type, AuthorKinds.Main, null, null, null, null, null, null, payload));
    }

    [Fact]
    public async Task EveryReference_GetsAnOrigin_InOrder()
    {
        var origins = await new RefTrustResolver(this.messages, this.events).ClassifyAsync(
            ["msg:1", "msg:2", "msg:3", "msg:4", "ev_mcp", "ev_file", "ev_clock", "ev_outcome", "ev_gone", "nonsense"],
            CancellationToken.None);

        Assert.Equal(
            [RefOrigin.Owner, RefOrigin.Agent, RefOrigin.Unknown, RefOrigin.External, RefOrigin.External, RefOrigin.External, RefOrigin.System, RefOrigin.Unknown, RefOrigin.Unknown, RefOrigin.Unknown],
            origins);
    }

    [Fact]
    public async Task ExternalInboundUserRow_IsNeverOwner()
    {
        var origins = await new RefTrustResolver(this.messages, this.events).ClassifyAsync(["msg:5"], CancellationToken.None);

        Assert.Equal([RefOrigin.External], origins);
    }

    [Fact]
    public async Task SignalEvents_AreNotTrustBearing()
    {
        var origins = await new RefTrustResolver(this.messages, this.events).ClassifyAsync(["ev_applied", "ev_invalidated", "ev_notify"], CancellationToken.None);

        Assert.All(origins, origin => Assert.Equal(RefOrigin.Unknown, origin));
    }
}
