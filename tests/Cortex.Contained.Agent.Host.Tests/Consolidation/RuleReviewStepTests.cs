using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class RuleReviewStepTests : IDisposable
{
    private const string LessonJson = """{"lessons":[{"kind":"owner_correction","target":"self-notes","refs":["msg:11"],"lesson":"Check the calendar before stating meeting times."}]}""";
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"review-{Guid.NewGuid():N}");
    private readonly MaintenanceStore maintenance;
    private readonly IReviewSource messages = Substitute.For<IReviewSource>();
    private readonly IEventQuery events = Substitute.For<IEventQuery>();
    private readonly IRuleProposalStore store = Substitute.For<IRuleProposalStore>();
    private readonly InMemoryRuleTargetFiles files = new();
    private readonly ScriptedLlm llm = new();
    private readonly List<RuleLesson> lessons = [];
    private string reviewerAnswer = LessonJson;

    public RuleReviewStepTests()
    {
        this.maintenance = new MaintenanceStore(this.dir);
        this.files.Files[RuleTargets.SelfNotes] = "## Tips\n- x";
        this.files.Files[RuleTargets.Skill("weather")] = "## Steps\n- y";
        this.messages.ListConversationMessagesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<MessageRecord>
            {
                ReviewTranscriptTests.Message(11, "user", "No, the meeting is at 10, not 9", 9),
                ReviewTranscriptTests.Message(12, "assistant", "Sorry, I fixed it.", 9, 1),
            });
        this.events.ListByTypesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<EventRecord>());
        this.events.ListUngroundedDeliveriesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<EventRecord>());
        this.store.AddLessonsAsync(Arg.Do<IReadOnlyList<RuleLesson>>(this.lessons.AddRange), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        this.llm.Answer((system, _) => system.StartsWith(ReviewPrompts.ReviewerMarker, StringComparison.Ordinal) ? this.reviewerAnswer : null);
    }

    public void Dispose()
    {
        this.maintenance.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    [Fact]
    public void MarkSkippedThrough_AdvancesTheLastReviewedDay_ButNeverBackwards()
    {
        var step = this.Step();
        step.MarkSkippedThrough(new DateOnly(2026, 11, 29));
        step.MarkSkippedThrough(new DateOnly(2026, 11, 25));

        Assert.Equal(new DateOnly(2026, 11, 29), this.maintenance.GetLastCompletedDate(RuleReviewStep.StateTaskName));
    }

    private RuleReviewStep Step()
    {
        var models = Substitute.For<IModelProvider>();
        models.MemoryModel.Returns("memory-model");
        var options = new ConsolidationOptions();
        return new RuleReviewStep(
            this.messages,
            this.events,
            this.store,
            this.files,
            new ConsolidationLlm(this.llm, models, () => options, NullLogger<ConsolidationLlm>.Instance),
            this.maintenance,
            ConsolidationTestKit.Time(30, 4),
            NullLogger<RuleReviewStep>.Instance);
    }

    private static StepContext Context(FakeActivity activity, string? cursor = null) => new(
        7,
        new DateOnly(2026, 11, 29),
        cursor,
        LlmBudget.For(new ConsolidationOptions()),
        activity,
        ConsolidationTestKit.Clock(ConsolidationTestKit.Time(30, 4)),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    [Fact]
    public async Task Yesterday_BecomesLessons_AndIsMarkedReviewed()
    {
        using var activity = new FakeActivity();

        var result = await this.Step().RunAsync(Context(activity), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        var lesson = Assert.Single(this.lessons);
        Assert.Equal(LessonKinds.OwnerCorrection, lesson.Kind);
        Assert.Equal(RuleTargets.SelfNotes, lesson.Target);
        Assert.Equal(["msg:11"], lesson.Refs);
        Assert.Equal("nightly:7", lesson.RunId);
        Assert.Equal(new DateOnly(2026, 11, 29), lesson.TargetDate);
        Assert.Equal(new DateOnly(2026, 11, 29), this.maintenance.GetLastCompletedDate(RuleReviewStep.StateTaskName));
        Assert.StartsWith("<transcript date=\"2026-11-29\">\n[msg:11 owner", this.llm.Requests[0].Messages[1].Content, StringComparison.Ordinal);
        Assert.Contains("weather", this.llm.Requests[0].Messages[0].Content!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChunkWithAssistantMessage_MarksTheLessonExternal()
    {
        using var activity = new FakeActivity();

        await this.Step().RunAsync(Context(activity), CancellationToken.None);

        Assert.True(Assert.Single(this.lessons).External);
    }

    [Fact]
    public async Task ChunkWithOnlyOwnerMessages_LeavesTheLessonOwnerSourced()
    {
        using var activity = new FakeActivity();
        this.messages.ListConversationMessagesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<MessageRecord> { ReviewTranscriptTests.Message(11, "user", "No, the meeting is at 10, not 9", 9) });

        await this.Step().RunAsync(Context(activity), CancellationToken.None);

        Assert.False(Assert.Single(this.lessons).External);
    }

    [Fact]
    public async Task MissedDays_AreAllReviewed_UpToThree()
    {
        using var activity = new FakeActivity();
        this.maintenance.SetLastCompletedDate(RuleReviewStep.StateTaskName, new DateOnly(2026, 11, 20));

        await this.Step().RunAsync(Context(activity), CancellationToken.None);

        await this.messages.Received(3).ListConversationMessagesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.Equal(new DateOnly(2026, 11, 23), this.maintenance.GetLastCompletedDate(RuleReviewStep.StateTaskName));
    }

    [Fact]
    public async Task Busy_PausesAtTheChunk_AndResumesThere()
    {
        using var activity = new FakeActivity { Reason = BusyReason.RecentOwnerMessage };

        var paused = await this.Step().RunAsync(Context(activity), CancellationToken.None);

        Assert.Equal(StepStatus.Paused, paused.Status);
        Assert.Equal("2026-11-29|0", paused.Cursor);
        Assert.Null(this.maintenance.GetLastCompletedDate(RuleReviewStep.StateTaskName));

        activity.Reason = BusyReason.None;
        var resumed = await this.Step().RunAsync(Context(activity, paused.Cursor), CancellationToken.None);

        Assert.Equal(StepStatus.Done, resumed.Status);
        Assert.Single(this.lessons);
    }

    [Fact]
    public async Task RefsNotInTheTranscript_ProduceNoLesson()
    {
        using var activity = new FakeActivity();
        this.reviewerAnswer = """{"lessons":[{"kind":"preference","refs":["msg:999"],"lesson":"Use metric units."}]}""";

        var result = await this.Step().RunAsync(Context(activity), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Empty(this.lessons);
    }

    [Theory]
    [InlineData(EventTypes.ReplyOutcome, "outcome", "replied", false)]
    [InlineData(EventTypes.ReplyOutcome, "outcome", "empty", true)]
    [InlineData(EventTypes.ReplyOutcome, "outcome", "reply_failed", true)]
    [InlineData(EventTypes.NotifySuppressed, "reason", "expired", false)]
    [InlineData(EventTypes.NotifySuppressed, "reason", "muted", true)]
    [InlineData(EventTypes.NotifyMuteAdded, "keyType", "topic", true)]
    [InlineData(EventTypes.MemoryInvalidated, "reason", "expired", true)]
    public void IsRelevantSignal_KeepsFailuresMutesAndInvalidations(string type, string key, string value, bool relevant)
    {
        var signal = new EventRecord(1, "ev_a", ConsolidationTestKit.Local(29, 9), type, AuthorKinds.System, null, null, null, null, null, null, new JsonObject { [key] = value });

        Assert.Equal(relevant, RuleReviewStep.IsRelevantSignal(signal));
    }

    [Fact]
    public async Task UngroundedDeliveries_ReachTheReviewerAsSignals()
    {
        using var activity = new FakeActivity();
        var signal = new EventRecord(
            9, "ev_sig", ConsolidationTestKit.Local(29, 7), EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask, "t_42", "discord-dm", "run_1", null, null, "op_1",
            new JsonObject
            {
                ["kind"] = "proactive",
                ["grounding"] = GroundingSpanCodec.Encode(new GroundingResult { Spans = [], TextSha = "0123456789abcdef", Grounded = 2, Ungrounded = 1 }),
            });
        this.events.ListUngroundedDeliveriesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<EventRecord> { signal });

        await this.Step().RunAsync(Context(activity), CancellationToken.None);

        Assert.Contains(this.llm.Requests, request => (request.Messages[^1].Content ?? string.Empty).Contains("[ev_sig signal delivery_attempted 07:00] kind=proactive author=scheduled_task/t_42 grounded=2 owner=0 not_found=1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void IsRelevantSignal_DeliveryWithValuesNotFound(int ungrounded, bool relevant)
    {
        var signal = new EventRecord(1, "ev_a", ConsolidationTestKit.Local(29, 9), EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask, null, null, null, null, null, null,
            new JsonObject { ["grounding"] = GroundingSpanCodec.Encode(new GroundingResult { Spans = [], TextSha = "0123456789abcdef", Ungrounded = ungrounded }) });

        Assert.Equal(relevant, RuleReviewStep.IsRelevantSignal(signal));
    }
}
