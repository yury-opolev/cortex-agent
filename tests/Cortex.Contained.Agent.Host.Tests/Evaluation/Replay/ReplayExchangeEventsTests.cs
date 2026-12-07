using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using static Cortex.Contained.Agent.Host.Tests.Evaluation.Replay.ReplayFixtures;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayExchangeEventsTests
{
    private static readonly string[] Private = ["discord-dm", "discord-voice"];

    private static EventRecord Event(long seq, DateTimeOffset at, string type, string? channel, JsonObject? payload = null, long? messageRowId = null, string authorKind = "emma") =>
        new(seq, "ev_" + seq, at, type, authorKind, null, channel, null, null, messageRowId, null, payload ?? []);

    [Fact]
    public void Build_ToolResultsAndFirstDeliveries_AttachToTheNextExchangeOfTheirChannel_OthersAreLeftOut()
    {
        var messages = new[]
        {
            Owner(1, "discord-dm", T0, "set a timer"),
            Emma(2, "discord-dm", T0.AddSeconds(5), "ok"),
            Owner(3, "discord-voice-default", T0.AddMinutes(1), "and a note"),
            Emma(4, "discord-voice-default", T0.AddMinutes(1).AddSeconds(5), "done"),
        };
        var events = new[]
        {
            Event(1, T0.AddSeconds(2), EventTypes.ToolResult, "discord-dm", new JsonObject { ["tool"] = "timer_start", ["ok"] = true }),
            Event(2, T0.AddSeconds(3), EventTypes.DeliveryAttempted, "discord-dm", new JsonObject { ["attempt"] = 1 }),
            Event(3, T0.AddSeconds(4), EventTypes.DeliveryAttempted, "discord-dm", new JsonObject { ["attempt"] = 2 }),
            Event(4, T0.AddMinutes(1).AddSeconds(2), EventTypes.ToolResult, "discord-voice", new JsonObject { ["tool"] = "note_add", ["ok"] = false }),
            Event(5, T0.AddSeconds(2), EventTypes.ToolResult, "discord-guild", new JsonObject { ["tool"] = "x", ["ok"] = true }),
            Event(6, T0.AddHours(1), EventTypes.ToolResult, "discord-dm", new JsonObject { ["tool"] = "late", ["ok"] = true }),
        };

        var exchanges = ReplayExchangeBuilder.Build(messages, Private, events);

        Assert.Equal(2, exchanges.Count);
        Assert.Equal(["ev_1", "ev_2"], exchanges[0].Events.Select(e => e.Id));
        Assert.Equal(["ev_4"], exchanges[1].Events.Select(e => e.Id));
    }

    [Fact]
    public void Build_WithoutAnEventSource_NothingIsAttachedAndNothingExcluded()
    {
        var exchanges = ReplayExchangeBuilder.Build([Owner(1, "discord-dm", T0, "a"), Emma(2, "discord-dm", T0.AddSeconds(5), "b", category: MessageCategory.Proactive)], Private);

        Assert.All(exchanges, e => Assert.Empty(e.Events));
        Assert.All(exchanges, e => Assert.Empty(e.UnverifiedIds));
        Assert.Equal(2, exchanges.Count);
    }

    [Fact]
    public void Build_ProactiveRows_ByTheirRecordedOrigin()
    {
        var messages = new[]
        {
            Emma(10, "discord-dm", T0, "from a private run", category: MessageCategory.Proactive),
            Emma(11, "discord-dm", T0.AddMinutes(1), "from a guild turn", category: MessageCategory.Proactive),
            Emma(12, "discord-dm", T0.AddMinutes(2), "no origin recorded", category: MessageCategory.Proactive),
        };
        var events = new[]
        {
            Event(1, T0, EventTypes.MessageSent, "discord-dm", new JsonObject { ["origin"] = "discord-voice" }, messageRowId: 10),
            Event(2, T0.AddMinutes(1), EventTypes.MessageSent, "discord-dm", new JsonObject { ["origin"] = "discord-guild" }, messageRowId: 11),
            Event(3, T0.AddMinutes(2), EventTypes.MessageSent, "discord-dm", new JsonObject(), messageRowId: 12),
        };

        var exchanges = ReplayExchangeBuilder.Build(messages, Private, events);

        Assert.Equal([10L, 12L], exchanges.SelectMany(e => e.Messages).Select(m => m.Id));
        Assert.Equal([12L], exchanges.SelectMany(e => e.UnverifiedIds));
    }

    [Fact]
    public void Build_Replies_ByTheirRecordedOrigin()
    {
        var messages = new[]
        {
            Owner(20, "discord-dm", T0, "hi"),
            Emma(21, "discord-dm", T0.AddSeconds(5), "hello"),
            Emma(22, "discord-dm", T0.AddMinutes(5), "result of a subagent started in the guild"),
            Emma(23, "discord-dm", T0.AddMinutes(6), "an older reply without a recorded origin"),
        };
        var events = new[]
        {
            Event(1, T0.AddSeconds(5), EventTypes.MessageSent, "discord-dm", new JsonObject { ["origin"] = "discord-dm" }, messageRowId: 21),
            Event(2, T0.AddMinutes(5), EventTypes.MessageSent, "discord-dm", new JsonObject { ["origin"] = "discord-guild" }, messageRowId: 22),
        };

        var exchanges = ReplayExchangeBuilder.Build(messages, Private, events);

        Assert.Equal([20L, 21L, 23L], exchanges.SelectMany(e => e.Messages).Select(m => m.Id));
        Assert.Empty(exchanges.SelectMany(e => e.UnverifiedIds));
    }
}
