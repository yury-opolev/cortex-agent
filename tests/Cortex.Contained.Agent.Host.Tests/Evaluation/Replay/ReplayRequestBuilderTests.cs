using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayRequestBuilderTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private const string Block = "<working_memory source=\"your own running notes\" updated=\"2026-11-30 09:59\">\n- Gym session · discord-voice · since 09:30 · touched just now: Day B\n</working_memory>";

    private static readonly DecisionPoint Point = new("p0001", "s", ReplaySessionTypes.Gym, "discord-voice-default", "discord-voice", 10, At, false, "next set?", null, null, string.Empty);

    private static readonly IReadOnlyList<LlmMessage> Window =
    [
        new() { Role = "user", Content = "warm-up done", Timestamp = At.AddMinutes(-5) },
        new() { Role = "assistant", Content = "great", Timestamp = At.AddMinutes(-5).AddSeconds(5) },
    ];

    private static readonly ConversationDigest Digest = new()
    {
        ConversationId = "discord-voice-default",
        ChannelId = "discord-voice",
        Version = 3,
        Content = "## Instructions and preferences\n(none)",
        CoversThroughTs = At.AddHours(-1),
        Source = DigestSources.Merge,
    };

    internal static ReplayPromptEnvironment Environment(IEventLog? events = null)
    {
        if (events is null)
        {
            events = Substitute.For<IEventLog>();
            events.ListRecentDeliveriesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<RecentDelivery>>([]));
        }

        return new ReplayPromptEnvironment(
            _ => Task.FromResult("You are Emma."),
            SelfNotes: null,
            Skills: null,
            SystemPrompts: null,
            HistoryTools: null,
            ImageAging: new FixedOptionsMonitor<ImageAgingConfig>(new ImageAgingConfig()),
            StateSnapshot: new FixedOptionsMonitor<StateSnapshotConfig>(new StateSnapshotConfig { Enabled = true, RecentHours = 24 }),
            Events: events,
            Zone: TimeZoneInfo.Utc,
            StampEnabled: true,
            NotifyNote: () => false,
            GroundingNote: () => false,
            MemoryNote: () => false);
    }

    private static ReplayRequestInput Input(string configurationId, string? block = null, ConversationDigest? digest = null, string extras = "") =>
        new(Point, ReplayMatrix.Configuration(new ReplayOptions(), configurationId), Window, digest, block, extras, new ReplayModelLimits(200_000, 8192));

    [Fact]
    public async Task BuildAsync_S0_SystemDigestWindowOwnerThenTheSnapshot_DeliveriesOnlyFromBeforeThePoint()
    {
        var events = Substitute.For<IEventLog>();
        events.ListRecentDeliveriesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RecentDelivery>>(
            [
                new("op_f", At.AddMinutes(2), "discord-dm", "send_message", "scheduled_task", "t_1", "label", "ev_future", 1, "acknowledged"),
                new("op_p", At.AddMinutes(-20), "discord-dm", "send_message", "scheduled_task", "t_1", "label", "ev_past", 1, "acknowledged"),
            ]));

        var request = await new ReplayRequestBuilder(Environment(events)).BuildAsync(Input("S0@claude-opus-5.5", Block, Digest), CancellationToken.None);

        var messages = request.Messages;
        Assert.Equal("system", messages[0].Role);
        Assert.DoesNotContain("## Working memory", messages[0].Content, StringComparison.Ordinal);
        Assert.Equal(LlmMessageType.CompactionSummary, messages[1].MessageType);
        Assert.Contains("<digest>", messages[1].Content, StringComparison.Ordinal);
        Assert.EndsWith("next set?", messages[^2].Content, StringComparison.Ordinal);
        Assert.Equal(LlmMessageType.StateTail, messages[^1].MessageType);
        Assert.Contains("voice: yes", messages[^1].Content, StringComparison.Ordinal);
        Assert.Contains("ev_past", messages[^1].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("ev_future", messages[^1].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("<working_memory", messages[^1].Content, StringComparison.Ordinal);
        Assert.Null(request.WorkingMemoryBlock);
    }

    [Fact]
    public async Task BuildAsync_S1After_WorkingMemoryFollowsTheSnapshotInTheFinalItem()
    {
        var request = await new ReplayRequestBuilder(Environment()).BuildAsync(Input("S1@claude-opus-5.5", Block, extras: "## Memory topic index\n- gym (1): Gym plan"), CancellationToken.None);

        var messages = request.Messages;
        Assert.Contains(ReplayRequestBuilder.WorkingMemoryNote.Trim(), messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("## Memory topic index", messages[0].Content, StringComparison.Ordinal);
        Assert.EndsWith("next set?", messages[^2].Content, StringComparison.Ordinal);
        Assert.StartsWith("<state_snapshot", messages[^1].Content, StringComparison.Ordinal);
        Assert.EndsWith("</working_memory>", messages[^1].Content, StringComparison.Ordinal);
        Assert.Equal(Block, request.WorkingMemoryBlock);
        Assert.StartsWith("<state_snapshot", request.StateBlock, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_S1Before_BlocksComeFirstInsideTheOwnersMessage()
    {
        var request = await new ReplayRequestBuilder(Environment()).BuildAsync(Input("S1B@claude-opus-5.5", Block), CancellationToken.None);

        var messages = request.Messages;
        var last = messages[^1];
        Assert.Equal(("user", LlmMessageType.Normal), (last.Role, last.MessageType));
        Assert.StartsWith("<state_snapshot", last.Content, StringComparison.Ordinal);
        Assert.Contains("</working_memory>\n\n", last.Content, StringComparison.Ordinal);
        Assert.EndsWith("next set?", last.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(messages, m => m.MessageType == LlmMessageType.StateTail);
        Assert.Contains(ReplayRequestBuilder.BeforePlacementNote.Trim(), messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Place_NoBlocks_LeavesTheRequestUnchanged()
    {
        List<LlmMessage> prepared = [new() { Role = "system", Content = "s" }, new() { Role = "user", Content = "hi" }];

        var request = ReplayTailPlacer.Place(prepared, null, TailPlacement.Before);

        Assert.Equal(["s", "hi"], request.Messages.Select(m => m.Content));
    }
}
