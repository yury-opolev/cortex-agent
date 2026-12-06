using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayRequestBuilderTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private static readonly ReplayWorkingMemoryThread GymThread = new("wm_gym", "Gym session", "Day B", ["discord-voice"], At.AddMinutes(-30), At.AddMinutes(-2), ["msg:1"]) { OwnerRefs = ["msg:1"] };
    private static readonly ReplayWorkingMemoryState Memory = new(4, At.AddMinutes(-1), [GymThread]);

    // What the shipped renderer makes of the version at the point: the block the models must see, byte for byte.
    private static readonly string Block = WorkingMemoryRenderer.RenderBlock(ReplayWorkingMemoryReflectorAdapter.ToThreads(Memory.Threads), At.AddMinutes(-1), At, TimeZoneInfo.Utc, 7, 12)!;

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

    private static ReplayRequestInput Input(string configurationId, ReplayWorkingMemoryState? memory = null, ConversationDigest? digest = null, string extras = "")
    {
        var options = new ReplayOptions();
        var configuration = ReplayMatrix.Configuration(options, configurationId);
        var shown = memory is null ? null : new ReplayWorkingMemoryInput(memory, new ReplayWorkingMemoryProfile(configuration.Setting.WorkingMemoryThreads, false, 12, 20_000), ["discord-voice"]);
        return new(Point, configuration, Window, digest, shown, extras, new ReplayModelLimits(200_000, 8192));
    }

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

        var request = await new ReplayRequestBuilder(Environment(events)).BuildAsync(Input("S0@claude-opus-5.5", Memory, Digest), CancellationToken.None);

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
    public async Task BuildAsync_S1After_ShippedShape_WorkingMemoryThenTheSnapshotInTheFinalItem_ShippedNote()
    {
        var request = await new ReplayRequestBuilder(Environment()).BuildAsync(Input("S1@claude-opus-5.5", Memory, extras: "## Memory topic index\n- gym (1): Gym plan"), CancellationToken.None);

        var messages = request.Messages;
        Assert.Contains(WorkingMemoryRenderer.SystemPromptNote.Trim(), messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("## Memory topic index", messages[0].Content, StringComparison.Ordinal);
        Assert.EndsWith("next set?", messages[^2].Content, StringComparison.Ordinal);
        Assert.Equal(LlmMessageType.StateTail, messages[^1].MessageType);
        Assert.StartsWith(Block + "\n<state_snapshot", messages[^1].Content, StringComparison.Ordinal);
        Assert.Equal(Block, request.WorkingMemoryBlock);
        Assert.StartsWith("<state_snapshot", request.StateBlock, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_S1Before_ShippedInsertion_ASeparateItemAheadOfTheOwnersMessage_NoReplayOwnNote()
    {
        var request = await new ReplayRequestBuilder(Environment()).BuildAsync(Input("S1B@claude-opus-5.5", Memory), CancellationToken.None);

        var messages = request.Messages;
        var owner = messages[^1];
        Assert.Equal(("user", LlmMessageType.Normal), (owner.Role, owner.MessageType));
        Assert.EndsWith("next set?", owner.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("<working_memory", owner.Content, StringComparison.Ordinal);
        var tail = messages[^2];
        Assert.Equal(("user", LlmMessageType.StateTail), (tail.Role, tail.MessageType));
        Assert.StartsWith(Block + "\n<state_snapshot", tail.Content, StringComparison.Ordinal);
        Assert.Contains(WorkingMemoryRenderer.SystemPromptNote.Trim(), messages[0].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("come first inside", messages[0].Content, StringComparison.Ordinal);
        Assert.Equal(Block, request.WorkingMemoryBlock);
    }

    [Fact]
    public async Task BuildAsync_S1_ANonPrivateChannelOrNoVersion_HasNoBlock_ButKeepsTheShippedNote()
    {
        var none = await new ReplayRequestBuilder(Environment()).BuildAsync(Input("S1@claude-opus-5.5", ReplayWorkingMemoryState.Empty), CancellationToken.None);

        Assert.Null(none.WorkingMemoryBlock);
        Assert.Contains(WorkingMemoryRenderer.SystemPromptNote.Trim(), none.Messages[0].Content, StringComparison.Ordinal);
        Assert.StartsWith("<state_snapshot", none.Messages[^1].Content, StringComparison.Ordinal);

        var guild = Input("S1@claude-opus-5.5", Memory) with { WorkingMemory = new ReplayWorkingMemoryInput(Memory, new ReplayWorkingMemoryProfile(7, false, 12, 20_000), ["discord-dm"]) };
        Assert.Null((await new ReplayRequestBuilder(Environment()).BuildAsync(guild, CancellationToken.None)).WorkingMemoryBlock);
    }
}