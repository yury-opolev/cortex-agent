using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Memory;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class MemoryIndexStepTests : IAsyncDisposable, IAsyncLifetime
{
    private const string GymIndex = "- Health: gym programme, rest timers";
    private readonly TempMessageStore temp = new();
    private readonly FakeIndexSource source = new();
    private readonly ScriptedLlm llm = new();
    private readonly FakeActivity activity = new();
    private readonly ConsolidationOptions options = new();
    private bool memoryEnabled = true;
    private Func<string, string?> model = _ => GymIndex;

    public MemoryIndexStepTests()
    {
        this.source.Titles.AddRange([new MemoryIndexTitle("m1", "Gym programme"), new MemoryIndexTitle("m2", "Rest timers")]);
        this.llm.Answer((system, user) => system == MemoryIndexPrompt.SystemPrompt ? this.model(user) : null);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        this.activity.Dispose();
        await this.temp.DisposeAsync();
    }

    private MessageStore Store => this.temp.Store;

    private MemoryIndexStep Step(ILogger<MemoryIndexStep>? logger = null, RichPromptGeneration? richPrompt = null)
    {
        var models = Substitute.For<IModelProvider>();
        models.MemoryModel.Returns("memory-model");
        return new MemoryIndexStep(
            this.source,
            this.Store,
            new ConsolidationLlm(this.llm, models, () => this.options, NullLogger<ConsolidationLlm>.Instance),
            () => this.memoryEnabled,
            () => this.options,
            logger ?? NullLogger<MemoryIndexStep>.Instance,
            richPrompt: richPrompt);
    }

    private StepContext Context() => new(
        7,
        new DateOnly(2026, 11, 29),
        null,
        LlmBudget.For(this.options),
        this.activity,
        ConsolidationTestKit.Clock(ConsolidationTestKit.Time(30, 4)),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    private Task<StepResult> RunAsync(ILogger<MemoryIndexStep>? logger = null) => this.Step(logger).RunAsync(this.Context(), CancellationToken.None);

    private Task<MemoryIndexVersion?> LatestAsync() => this.Store.GetLatestMemoryIndexAsync(CancellationToken.None);

    private async Task<List<string>> IndexEventPayloadsAsync()
    {
        await using var connection = await this.temp.Store.OpenReaderAsync(CancellationToken.None);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Payload FROM Events WHERE Type LIKE 'memory_index%';";
        var payloads = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            payloads.Add(reader.GetString(0));
        }

        return payloads;
    }

    [Fact]
    public async Task FirstBuild_CallsOnce_AndStoresVersionOne()
    {
        var result = await this.RunAsync();

        Assert.Equal(StepStatus.Done, result.Status);
        var request = Assert.Single(this.llm.Requests);
        Assert.Equal(MemoryIndexPrompt.SystemPrompt, request.Messages[0].Content);
        Assert.Equal("<previous_index>\n</previous_index>\n\n<titles>\nGym programme\nRest timers\n</titles>", request.Messages[1].Content);
        Assert.Equal(MemoryIndexPrompt.MaxOutputTokens, request.MaxTokens);
        Assert.Equal(
            new MemoryIndexVersion(1, GymIndex, MemoryIndexTitles.Fingerprint(this.source.Titles), 2, ConsolidationTestKit.Local(30, 4), MemoryIndexSources.Nightly),
            await this.LatestAsync());
        Assert.Equal(1, result.Counts["index_built"]);
        Assert.Equal(2, result.Counts["memories"]);
    }

    [Fact]
    public async Task EveryRun_InvalidatesTheRichPrompt_WhateverTheOutcome()
    {
        var generation = new RichPromptGeneration();
        var step = this.Step(richPrompt: generation);

        await step.RunAsync(this.Context(), CancellationToken.None);
        await step.RunAsync(this.Context(), CancellationToken.None);
        this.memoryEnabled = false;
        await step.RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(3, generation.Current);
    }

    [Fact]
    public async Task UnchangedTitles_MakeNoSecondCall()
    {
        await this.RunAsync();

        var result = await this.RunAsync();

        Assert.Single(this.llm.Requests);
        Assert.Equal(1, result.Counts["index_unchanged"]);
        Assert.Equal(1, (await this.LatestAsync())!.Version);
    }

    [Fact]
    public async Task ChangedTitles_CallOnce_PassThePreviousIndex_AndStoreANewVersion()
    {
        await this.RunAsync();
        this.source.Titles.Add(new MemoryIndexTitle("m3", "Coffee habits"));
        this.model = _ => GymIndex + "\n- Food: coffee habits";

        var result = await this.RunAsync();

        Assert.Equal(2, this.llm.Requests.Count);
        Assert.Equal(
            "<previous_index>\n" + GymIndex + "\n</previous_index>\n\n<titles>\nCoffee habits\nGym programme\nRest timers\n</titles>",
            this.llm.Requests[1].Messages[1].Content);
        var latest = await this.LatestAsync();
        Assert.Equal(2, latest!.Version);
        Assert.Equal(3, latest.MemoryCount);
        Assert.Equal(GymIndex + "\n- Food: coffee habits", latest.Content);
        Assert.Equal(1, result.Counts["index_built"]);
    }

    [Fact]
    public async Task ZeroMemories_StoresAnEmptyIndex_WithoutACall()
    {
        this.source.Titles.Clear();

        var result = await this.RunAsync();
        var again = await this.RunAsync();

        Assert.Empty(this.llm.Requests);
        var latest = await this.LatestAsync();
        Assert.Equal(1, latest!.Version);
        Assert.Equal(string.Empty, latest.Content);
        Assert.Equal(0, latest.MemoryCount);
        Assert.False(latest.IsMarker);
        Assert.Equal(1, result.Counts["index_empty"]);
        Assert.Equal(1, result.Counts["index_built"]);
        Assert.Equal(1, again.Counts["index_unchanged"]);
    }

    [Fact]
    public async Task MemoryDisabled_ClearsTheIndex_WithoutACall()
    {
        await this.RunAsync();
        this.memoryEnabled = false;

        var result = await this.RunAsync();

        Assert.Single(this.llm.Requests);
        Assert.True((await this.LatestAsync())!.IsMarker);
        Assert.Equal(1, result.Counts["skipped_memory_disabled"]);
        Assert.Equal(1, result.Counts["index_cleared"]);
    }

    [Fact]
    public async Task MemoryDisabled_NothingBuilt_WritesNothing()
    {
        this.memoryEnabled = false;

        var result = await this.RunAsync();

        Assert.Empty(this.llm.Requests);
        Assert.Null(await this.LatestAsync());
        Assert.False(result.Counts.ContainsKey("index_cleared"));
    }

    [Fact]
    public async Task AfterAClear_TheIndexIsRebuiltFromScratch()
    {
        await this.RunAsync();
        await this.Store.ClearMemoryIndexAsync(MemoryIndexClearReasons.MemoryReset, ConsolidationTestKit.Local(30, 5), CancellationToken.None);

        await this.RunAsync();

        Assert.Equal(2, this.llm.Requests.Count);
        Assert.StartsWith("<previous_index>\n</previous_index>", this.llm.Requests[1].Messages[1].Content, StringComparison.Ordinal);
        var latest = await this.LatestAsync();
        Assert.Equal(3, latest!.Version);
        Assert.Equal(GymIndex, latest.Content);
    }

    [Theory]
    [InlineData("Health: gym programme", MemoryIndexRules.LineShape)]
    [InlineData("- Health: gym three times, 5k runs", MemoryIndexRules.Digits)]
    [InlineData("- Keys: sk_" + "live_" + "aBcDeFgHiJkLmNoPqRsT12", MemoryIndexRules.Secret)]
    public async Task InvalidOutput_KeepsThePreviousIndex_AndCountsTheRule(string output, string rule)
    {
        await this.RunAsync();
        this.source.Titles.Add(new MemoryIndexTitle("m3", "Coffee habits"));
        this.model = _ => output;

        var result = await this.RunAsync();

        var latest = await this.LatestAsync();
        Assert.Equal(1, latest!.Version);
        Assert.Equal(GymIndex, latest.Content);
        Assert.Equal(1, result.Counts["index_rejected"]);
        Assert.Equal(1, result.Counts["index_rejected_" + rule]);
    }

    [Fact]
    public async Task RejectedOutput_IsRetriedOnce_NamingTheRule_AndTheSecondAnswerIsStored()
    {
        var answers = new Queue<string>(["- Gaming: Zqconsole9", GymIndex]);
        this.model = _ => answers.Dequeue();

        var result = await this.RunAsync();

        Assert.Equal(2, this.llm.Requests.Count);
        var first = this.llm.Requests[0].Messages[1].Content!;
        var retry = this.llm.Requests[1].Messages[1].Content!;
        Assert.StartsWith(first, retry, StringComparison.Ordinal);
        Assert.Equal(MemoryIndexPrompt.BuildRetryPrompt(first, MemoryIndexRules.Digits), retry);
        Assert.DoesNotContain("Zqconsole9", retry, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MemoryIndexPrompt.MaxOutputTokens, this.llm.Requests[1].MaxTokens);
        Assert.Equal(GymIndex, (await this.LatestAsync())!.Content);
        Assert.Equal(1, result.Counts["index_built"]);
        Assert.Equal(1, result.Counts["index_retried"]);
        Assert.Equal(1, result.Counts["index_retry_" + MemoryIndexRules.Digits]);
        Assert.False(result.Counts.ContainsKey("index_rejected"));
    }

    [Fact]
    public async Task KeywordFromADeletedTitle_IsRetried_NamingTheUngroundedRule()
    {
        var answers = new Queue<string>(["- Health: gym programme, swimming lessons", GymIndex]);
        this.model = _ => answers.Dequeue();

        var result = await this.RunAsync();

        Assert.Equal(2, this.llm.Requests.Count);
        Assert.Equal(
            MemoryIndexPrompt.BuildRetryPrompt(this.llm.Requests[0].Messages[1].Content!, MemoryIndexRules.Ungrounded),
            this.llm.Requests[1].Messages[1].Content);
        Assert.DoesNotContain("swimming", this.llm.Requests[1].Messages[1].Content!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(GymIndex, (await this.LatestAsync())!.Content);
        Assert.Equal(1, result.Counts["index_retry_" + MemoryIndexRules.Ungrounded]);
    }

    [Fact]
    public async Task RejectedTwice_KeepsThePreviousIndex_AndCountsTheFinalRule()
    {
        await this.RunAsync();
        this.source.Titles.Add(new MemoryIndexTitle("m3", "Coffee habits"));
        var answers = new Queue<string>(["- Gaming: PS5", "Health: gym programme"]);
        this.model = _ => answers.Dequeue();

        var result = await this.RunAsync();

        Assert.Equal(3, this.llm.Requests.Count);
        Assert.Equal(1, (await this.LatestAsync())!.Version);
        Assert.Equal(1, result.Counts["index_retried"]);
        Assert.Equal(1, result.Counts["index_rejected"]);
        Assert.Equal(1, result.Counts["index_rejected_" + MemoryIndexRules.LineShape]);
        Assert.False(result.Counts.ContainsKey("index_built"));
    }

    [Fact]
    public async Task RetryWithoutBudget_KeepsThePreviousIndex_AsRejected()
    {
        this.options.StepCaps.Index = 1;
        this.model = _ => "- Gaming: PS5";

        var result = await this.RunAsync();

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Single(this.llm.Requests);
        Assert.Null(await this.LatestAsync());
        Assert.Equal(1, result.Counts["index_rejected_" + MemoryIndexRules.Digits]);
    }

    [Fact]
    public async Task OwnerBusyBeforeTheRetry_Pauses()
    {
        this.activity.Script.Enqueue(BusyReason.None);
        this.activity.Reason = BusyReason.RecentOwnerMessage;
        this.model = _ => "- Gaming: PS5";

        var result = await this.RunAsync();

        Assert.Equal(StepStatus.Paused, result.Status);
        Assert.Single(this.llm.Requests);
        Assert.Null(await this.LatestAsync());
    }

    [Fact]
    public async Task RunawayOutput_IsRejected_NotTruncated()
    {
        this.model = _ => "- Health: " + new string('a', 30_000);

        var result = await this.RunAsync();

        Assert.Null(await this.LatestAsync());
        Assert.Equal(1, result.Counts["index_rejected_" + MemoryIndexRules.Runaway]);
    }

    [Fact]
    public async Task OutputCutAtTheTokenLimit_IsRejected()
    {
        this.llm.Handler = (_, _) => Task.FromResult(new LlmCompletionResult { Success = true, Content = "- Health: gym programme, rest", FinishReason = "length" });

        var result = await this.RunAsync();

        Assert.Null(await this.LatestAsync());
        Assert.Equal(1, result.Counts["index_rejected_" + MemoryIndexRules.Truncated]);
    }

    [Fact]
    public async Task ProviderFailure_KeepsThePreviousIndex()
    {
        this.model = _ => null;

        var result = await this.RunAsync();

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Null(await this.LatestAsync());
        Assert.Equal(1, result.Counts["index_failed"]);
    }

    [Fact]
    public async Task OutOfBudget_StopsWithoutWritingOrACursor()
    {
        this.options.StepCaps.Index = 0;

        var result = await this.RunAsync();

        Assert.Equal(StepStatus.BudgetExhausted, result.Status);
        Assert.Null(result.Cursor);
        Assert.Empty(this.llm.Requests);
        Assert.Null(await this.LatestAsync());
    }

    [Fact]
    public async Task OwnerBusy_PausesWithoutACall()
    {
        this.activity.Reason = BusyReason.RecentOwnerMessage;

        var result = await this.RunAsync();

        Assert.Equal(StepStatus.Paused, result.Status);
        Assert.Empty(this.llm.Requests);
    }

    [Fact]
    public async Task MemoryDeletedDuringTheCall_ItsKeywordsAreNotStored()
    {
        // The delete happens after the titles were read and before the write; its prune found nothing to do yet.
        this.source.Titles.Add(new MemoryIndexTitle("m3", "Health log"));
        var startedWith = this.source.Titles.ToList();
        this.model = _ =>
        {
            this.source.Titles.RemoveAt(1);
            return GymIndex;
        };

        var result = await this.RunAsync();

        var latest = await this.LatestAsync();
        Assert.Equal("- Health: gym programme", latest!.Content);
        Assert.Equal(MemoryIndexTitles.Fingerprint(startedWith), latest.Fingerprint);
        Assert.Equal(1, result.Counts["index_built"]);
        Assert.Equal(1, result.Counts["index_pruned_before_write"]);
    }

    [Fact]
    public async Task EveryMemoryDeletedDuringTheCall_StoresAnEmptyIndex()
    {
        this.model = _ =>
        {
            this.source.Titles.Clear();
            return GymIndex;
        };

        await this.RunAsync();

        var latest = await this.LatestAsync();
        Assert.Equal(string.Empty, latest!.Content);
        Assert.False(latest.IsMarker);
    }

    [Fact]
    public async Task NothingChangedDuringTheCall_StoresTheValidatedIndexUnchanged()
    {
        var result = await this.RunAsync();

        Assert.Equal(GymIndex, (await this.LatestAsync())!.Content);
        Assert.False(result.Counts.ContainsKey("index_pruned_before_write"));
    }

    [Fact]
    public async Task ResetDuringTheCall_DropsTheBuild()
    {
        this.llm.Handler = async (_, _) =>
        {
            await this.Store.ClearMemoryIndexAsync(MemoryIndexClearReasons.MemoryReset, ConsolidationTestKit.Local(30, 4), CancellationToken.None);
            return new LlmCompletionResult { Success = true, Content = GymIndex };
        };

        var result = await this.RunAsync();

        Assert.Equal(1, result.Counts["index_conflict"]);
        Assert.True((await this.LatestAsync())!.IsMarker);
    }

    [Fact]
    public async Task LogsAndEvents_CarryNoTitleOrIndexText()
    {
        var logger = new CapturingLogger<MemoryIndexStep>();
        this.source.Titles.Add(new MemoryIndexTitle("m3", "Zqkeyword holiday plan"));
        this.model = _ => "- Zqtopic: zqkeyword";
        await this.RunAsync(logger);
        this.source.Titles.Add(new MemoryIndexTitle("m4", "Zqother"));
        this.model = _ => "- Zqtopic: zqkeyword, 5";

        await this.RunAsync(logger);

        var events = await this.IndexEventPayloadsAsync();
        Assert.NotEmpty(logger.Messages);
        Assert.NotEmpty(events);
        var everything = string.Join("\n", logger.Messages.Concat(events));
        Assert.DoesNotContain("zq", everything, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeIndexSource : IMemoryIndexSource
    {
        public List<MemoryIndexTitle> Titles { get; } = [];

        public Task<IReadOnlyList<MemoryIndexTitle>> ListTitlesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MemoryIndexTitle>>([.. this.Titles]);
    }
}
