using System.Text.RegularExpressions;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed partial class MemoryHygieneStepTests : IDisposable
{
    private static readonly DateOnly Target = new(2026, 11, 29);
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"hygiene-{Guid.NewGuid():N}");
    private readonly MaintenanceStore store;
    private readonly FakeHygieneSource source = new();
    private readonly FakeInvalidator invalidator = new();
    private readonly ScriptedLlm llm = new();
    private readonly FakeActivity activity = new();
    private readonly IEventLog log = Substitute.For<IEventLog>();
    private readonly List<EventDraft> events = [];
    private readonly ConsolidationOptions options = new();
    private readonly Dictionary<string, string> verdicts = new(StringComparer.Ordinal);
    private bool memoryEnabled = true;

    public MemoryHygieneStepTests()
    {
        this.store = new MaintenanceStore(this.dir);
        this.log.AppendAsync(Arg.Do<EventDraft>(this.events.Add), Arg.Any<CancellationToken>()).Returns("ev_1");
        var models = Substitute.For<IModelProvider>();
        models.MemoryModel.Returns("memory-model");
        this.llm.Answer((system, user) => system == HygieneJudge.SystemPrompt ? this.Decide(user) : null);
        this.Models = models;
    }

    private IModelProvider Models { get; }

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

    /// <summary>Answers with <see cref="verdicts"/> (id → decision JSON) for the ids in the prompt; others are kept.</summary>
    private string Decide(string user)
    {
        var decisions = IdInPrompt().Matches(user)
            .Select(m => m.Groups["id"].Value)
            .Select(id => this.verdicts.TryGetValue(id, out var decision) ? decision : $"{{\"id\":\"{id}\",\"action\":\"keep\"}}");
        return "{\"decisions\":[" + string.Join(",", decisions) + "]}";
    }

    [GeneratedRegex("\"id\":\"(?<id>[^\"]+)\"")]
    private static partial Regex IdInPrompt();

    private static HygieneMemory Memory(string id, string content, int day, int hour = 9, params string[] sources) =>
        new(id, content, ConsolidationTestKit.Local(1, 9), ConsolidationTestKit.Local(day, hour), sources);

    private MemoryHygieneStep Step() => new(
        this.source,
        this.invalidator,
        new ConsolidationLlm(this.llm, this.Models, () => this.options, NullLogger<ConsolidationLlm>.Instance),
        this.store,
        _ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal)),
        () => this.memoryEnabled,
        () => this.options,
        new ConsolidationEventRecorder(this.log, ConsolidationTestKit.Time(30, 4), NullLogger<ConsolidationEventRecorder>.Instance),
        NullLogger<MemoryHygieneStep>.Instance);

    private StepContext Context(string? cursor = null) => new(
        7,
        Target,
        cursor,
        LlmBudget.For(this.options),
        this.activity,
        ConsolidationTestKit.Clock(ConsolidationTestKit.Time(30, 4)),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    [Fact]
    public async Task Contradiction_InARecentCluster_DeletesTheOlderMemory_AndRecordsTheEvent()
    {
        this.source.Memories.AddRange([Memory("old", "Owner lives in Lyon", 20, 9, "msg:1"), Memory("new", "Owner moved to Paris, no longer in Lyon", 29, 9, "msg:2")]);
        this.source.Neighbours["new"] = ["old"];
        this.verdicts["old"] = """{"id":"old","action":"invalidate","reason":"contradicted","byMemoryId":"new"}""";

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        var done = Assert.Single(this.invalidator.Done);
        Assert.Equal("old", done.Victim.MemoryId);
        Assert.Equal("new", done.Survivor!.MemoryId);
        Assert.Equal(1, result.Counts["invalidated_contradicted"]);
        var draft = Assert.Single(this.events);
        Assert.Equal(EventTypes.MemoryInvalidated, draft.Type);
        Assert.Equal("nightly:7", draft.RunId);
        Assert.Equal(Target, this.store.GetLastCompletedDate(MemoryHygieneStep.StateTaskName));
    }

    [Fact]
    public async Task OwnerEditedMemory_IsNeverDeleted()
    {
        this.source.Memories.AddRange([Memory("old", "Owner lives in Lyon", 20, 9, "owner-edit:2026-11-20"), Memory("new", "Owner moved to Paris", 29)]);
        this.source.Neighbours["new"] = ["old"];
        this.verdicts["old"] = """{"id":"old","action":"invalidate","reason":"contradicted","byMemoryId":"new"}""";

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Empty(this.invalidator.Done);
        Assert.Equal(1, result.Counts["blocked_owner_edit"]);
        Assert.Empty(this.events);
    }

    [Fact]
    public async Task PastAppointment_IsExpired_FutureOneIsNeverSentToTheJudge()
    {
        this.source.Memories.AddRange([Memory("dentist", "Dentist appointment on 2026-11-27", 20), Memory("future", "Dentist appointment on 2026-12-02", 20)]);
        this.verdicts["dentist"] = """{"id":"dentist","action":"invalidate","reason":"expired"}""";

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal("dentist", Assert.Single(this.invalidator.Done).Victim.MemoryId);
        Assert.Equal(1, result.Counts["batches"]);
        Assert.DoesNotContain(this.llm.Requests, r => r.Messages[1].Content!.Contains("future", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NightlyCap_StopsAtTenDeletions()
    {
        for (var i = 0; i < 12; i++)
        {
            var id = $"e{i:00}";
            this.source.Memories.Add(Memory(id, $"Call the plumber on 2026-11-25 about job {i}", 20, 9 + (i % 10)));
            this.verdicts[id] = $$"""{"id":"{{id}}","action":"invalidate","reason":"expired"}""";
        }

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(10, this.invalidator.Done.Count);
        Assert.Equal(1, result.Counts["cap_reached"]);
    }

    [Fact]
    public async Task BusyBeforeTheSecondCluster_PausesAfterTheFirst_AndResumesWithoutRejudgingIt()
    {
        this.source.Memories.AddRange(
        [
            Memory("a-old", "Owner drives a Golf", 10), Memory("a-new", "Owner drives a Tesla", 29, 8),
            Memory("b-old", "Owner works at Acme", 10), Memory("b-new", "Owner works at Globex", 29, 9),
        ]);
        this.source.Neighbours["a-new"] = ["a-old"];
        this.source.Neighbours["b-new"] = ["b-old"];
        this.activity.Script.Enqueue(BusyReason.None);
        this.activity.Script.Enqueue(BusyReason.RecentOwnerMessage);

        var paused = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Paused, paused.Status);
        Assert.StartsWith("7|recent|", paused.Cursor, StringComparison.Ordinal);
        Assert.Single(this.llm.Requests);

        var resumed = await this.Step().RunAsync(this.Context(paused.Cursor), CancellationToken.None);

        Assert.Equal(StepStatus.Done, resumed.Status);
        Assert.Equal(2, this.llm.Requests.Count);
        Assert.Contains("b-new", this.llm.Requests[1].Messages[1].Content!, StringComparison.Ordinal);
        Assert.DoesNotContain("a-new", this.llm.Requests[1].Messages[1].Content!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemoryDisabled_SkipsEverything()
    {
        this.memoryEnabled = false;
        this.source.Memories.Add(Memory("dentist", "Dentist appointment on 2026-11-27", 20));

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Equal(1, result.Counts["skipped_memory_disabled"]);
        Assert.Empty(this.llm.Requests);
    }

    [Fact]
    public async Task EventPayload_HasNoMemoryText()
    {
        this.source.Memories.Add(Memory("dentist", "Dentist appointment on 2026-11-27", 20, 9, "msg:5"));
        this.verdicts["dentist"] = """{"id":"dentist","action":"invalidate","reason":"expired"}""";

        await this.Step().RunAsync(this.Context(), CancellationToken.None);

        var payload = Assert.Single(this.events).Payload;
        Assert.DoesNotContain("Dentist", payload.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("msg:5", payload["sources"]![0]!.GetValue<string>());
        Assert.False(payload.ContainsKey("supersededBy"));
        Assert.Empty(payload["evidenceRefs"]!.AsArray());
    }

    private sealed class FakeHygieneSource : IHygieneMemorySource
    {
        public List<HygieneMemory> Memories { get; } = [];

        public Dictionary<string, List<string>> Neighbours { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<HygieneMemory>> ListAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<HygieneMemory>>([.. this.Memories]);

        public Task<IReadOnlyList<HygieneMemory>> FindNeighboursAsync(HygieneMemory memory, float minScore, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<HygieneMemory>>(
                [.. this.Neighbours.GetValueOrDefault(memory.MemoryId, []).Select(id => this.Memories.Single(m => m.MemoryId == id)).Take(limit)]);
    }

    private sealed class FakeInvalidator : IMemoryInvalidator
    {
        public List<HygieneInvalidation> Done { get; } = [];

        public int? ThrowOnCall { get; set; }

        public Task<bool> InvalidateAsync(HygieneInvalidation invalidation, CancellationToken cancellationToken)
        {
            if (this.ThrowOnCall == this.Done.Count + 1)
            {
                throw new IOException("simulated crash");
            }

            this.Done.Add(invalidation);
            return Task.FromResult(true);
        }
    }

    [Theory]
    [InlineData("timebound|0||9")]
    [InlineData("6|timebound|0||9")]
    public async Task CursorFromAnEarlierNight_RestartsAtRecent_AndDoesNotChargeTheCap(string cursor)
    {
        this.source.Memories.AddRange([Memory("old", "Owner lives in Lyon", 20, 9, "msg:1"), Memory("new", "Owner moved to Paris, no longer in Lyon", 29, 9, "msg:2")]);
        this.source.Neighbours["new"] = ["old"];
        this.verdicts["old"] = """{"id":"old","action":"invalidate","reason":"contradicted","byMemoryId":"new"}""";

        var result = await this.Step().RunAsync(this.Context(cursor), CancellationToken.None);

        Assert.Equal("old", Assert.Single(this.invalidator.Done).Victim.MemoryId);
        Assert.Equal(1, result.Counts["invalidated_contradicted"]);
        Assert.False(result.Counts.ContainsKey("cap_reached"));
    }

    [Fact]
    public async Task EachInvalidation_IsPersistedInTheStepCursor_SoACrashCannotResetTheCap()
    {
        foreach (var id in new[] { "e1", "e2", "e3" })
        {
            this.source.Memories.Add(Memory(id, $"Call the plumber on 2026-11-25 about {id}", 20));
            this.verdicts[id] = $$"""{"id":"{{id}}","action":"invalidate","reason":"expired"}""";
        }

        this.invalidator.ThrowOnCall = 2;
        this.store.UpsertStep(7, ConsolidationSteps.Hygiene, MaintenanceStatuses.Running, null, 0, null);

        await Assert.ThrowsAsync<IOException>(() => this.Step().RunAsync(this.Context(), CancellationToken.None));

        var cursor = Assert.Single(this.store.ListSteps(7)).Cursor!;
        Assert.Equal("1", cursor.Split('|')[^1]);
    }
}