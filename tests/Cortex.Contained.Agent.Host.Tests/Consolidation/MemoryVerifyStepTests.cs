using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed partial class MemoryVerifyStepTests : IDisposable
{
    private const string GymMessage = "I moved my gym days to Tuesday and Thursday";
    private static readonly DateOnly Yesterday = new(2026, 11, 29);
    private static readonly HygieneMemory Gym = new("gym", "The owner trains on Monday and Wednesday", ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(10, 9), ["msg:3"]);
    private static readonly HygieneMemory Fresh = new("fresh", "The owner wants to train three times a week", ConsolidationTestKit.Local(29, 23), ConsolidationTestKit.Local(29, 23), ["msg:11"]);

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"verify-{Guid.NewGuid():N}");
    private readonly MaintenanceStore store;
    private readonly IReviewSource messages = Substitute.For<IReviewSource>();
    private readonly FakeVerifySource source = new();
    private readonly ScriptedLlm llm = new();
    private readonly FakeActivity activity = new();
    private readonly ConsolidationOptions options = new();
    private readonly Dictionary<DateOnly, List<MessageRecord>> days = [];
    private readonly HashSet<string> quarantinedIds = new(StringComparer.Ordinal);
    private Func<string, string> judge = _ => """{"verdicts":[]}""";
    private bool memoryEnabled = true;

    public MemoryVerifyStepTests()
    {
        this.store = new MaintenanceStore(this.dir);
        this.days[Yesterday] = [VerifyChunksTests.Message(11, "user", GymMessage, 29, 9), VerifyChunksTests.Message(12, "assistant", "Noted.", 29, 9, 1)];
        this.messages.ListConversationMessagesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => (IReadOnlyList<MessageRecord>)this.days.GetValueOrDefault(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(ci.ArgAt<DateTimeOffset>(0), ConsolidationTestKit.Paris).DateTime), []));
        this.source.Memories.AddRange([Gym, Fresh]);
        this.source.Hits[GymMessage] = ["gym"];
        this.llm.Answer((system, user) => system == VerifyJudge.SystemPrompt ? this.judge(user) : null);
    }

    public void Dispose()
    {
        this.store.Dispose();
        this.activity.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private static string Verdicts(params string[] entries) => "{\"verdicts\":[" + string.Join(",", entries) + "]}";

    private MemoryVerifyStep Step()
    {
        var models = Substitute.For<IModelProvider>();
        models.MemoryModel.Returns("memory-model");
        return new MemoryVerifyStep(
            this.messages,
            new VerifyCandidateFinder(this.source),
            new ConsolidationLlm(this.llm, models, () => this.options, NullLogger<ConsolidationLlm>.Instance),
            this.store,
            _ => Task.FromResult<IReadOnlySet<string>>(this.quarantinedIds),
            () => this.memoryEnabled,
            () => this.options,
            NullLogger<MemoryVerifyStep>.Instance);
    }

    private StepContext Context(string? cursor = null) => new(
        7,
        Yesterday,
        cursor,
        LlmBudget.For(this.options),
        this.activity,
        ConsolidationTestKit.Clock(ConsolidationTestKit.Time(30, 4)),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    [Fact]
    public async Task Yesterday_IsJudgedOncePerChunk_AndMarkedVerified()
    {
        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        var request = Assert.Single(this.llm.Requests);
        Assert.Equal(VerifyJudge.SystemPrompt, request.Messages[0].Content);
        Assert.StartsWith("<transcript date=\"2026-11-29\">\n[msg:11 owner", request.Messages[1].Content, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"fresh\",\"createdFromThisTranscript\":true", request.Messages[1].Content, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"gym\",\"createdFromThisTranscript\":false", request.Messages[1].Content, StringComparison.Ordinal);
        Assert.Equal(1, result.Counts["chunks"]);
        Assert.Equal(2, result.Counts["memories_checked"]);
        Assert.Equal(1, result.Counts["days"]);
        Assert.Equal(Yesterday, this.store.GetLastCompletedDate(MemoryVerifyStep.StateTaskName));
    }

    [Fact]
    public async Task ConfirmedAndUnlistedNotes_AreCountedOnly()
    {
        this.judge = _ => Verdicts("""{"memoryId":"gym","kind":"fact","verdict":"confirmed","refs":["msg:11"]}""");

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(1, result.Counts["verdict_confirmed"]);
        Assert.Equal(1, result.Counts["verdict_none"]);
    }

    [Fact]
    public async Task ChunkWithoutOwnerMessages_IsSkippedWithoutACall()
    {
        this.days[Yesterday] = [VerifyChunksTests.Message(12, "assistant", "Good morning! Your reminder is set.", 29, 9)];

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Empty(this.llm.Requests);
        Assert.Equal(1, result.Counts["chunks_no_owner"]);
        Assert.Equal(Yesterday, this.store.GetLastCompletedDate(MemoryVerifyStep.StateTaskName));
    }

    [Fact]
    public async Task ChunkWithoutRelatedMemories_IsSkippedWithoutACall()
    {
        this.source.Memories.Clear();
        this.source.Hits.Clear();

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Empty(this.llm.Requests);
        Assert.Equal(1, result.Counts["chunks_no_memories"]);
    }

    [Fact]
    public async Task OutOfBudget_StopsAtTheChunk_WithAContentFreeCursor()
    {
        this.options.StepCaps.Verify = 0;

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.BudgetExhausted, result.Status);
        Assert.Equal("2026-11-29|0|7|0", result.Cursor);
        Assert.Null(this.store.GetLastCompletedDate(MemoryVerifyStep.StateTaskName));
    }

    [Fact]
    public async Task OwnerBusy_PausesAtTheChunk()
    {
        this.activity.Reason = BusyReason.TurnInFlight;

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Paused, result.Status);
        Assert.Equal("2026-11-29|0|7|0", result.Cursor);
        Assert.Empty(this.llm.Requests);
    }

    [Fact]
    public async Task CursorPastTheLastChunk_FinishesTheDayWithoutACall()
    {
        var result = await this.Step().RunAsync(this.Context("2026-11-29|1|7|0"), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Empty(this.llm.Requests);
        Assert.Equal(Yesterday, this.store.GetLastCompletedDate(MemoryVerifyStep.StateTaskName));
    }

    [Fact]
    public async Task MemoryDisabled_IsSkippedWithoutCalls_AndKeepsTheDay()
    {
        this.memoryEnabled = false;

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Equal(1, result.Counts["skipped_memory_disabled"]);
        Assert.Empty(this.llm.Requests);
        Assert.Null(this.store.GetLastCompletedDate(MemoryVerifyStep.StateTaskName));
    }
}
