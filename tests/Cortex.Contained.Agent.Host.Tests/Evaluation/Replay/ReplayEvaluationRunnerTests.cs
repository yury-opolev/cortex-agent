using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Evaluation;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Cortex.Contained.Agent.Host.Tests.Evaluation.Replay.ReplayFixtures;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayEvaluationRunnerTests : IDisposable
{
    private const string Dm = "discord-dm";
    private const string AllA = """{"winner":"A","criteria":{"thread":"A","correct":"A","action":"A","channel":"A","useful":"A"},"reason":"r"}""";
    private readonly string dir = Path.Combine(Path.GetTempPath(), "replay-run-" + Guid.NewGuid().ToString("N"));
    private readonly ScriptedLlm llm = new();
    private readonly ReplayRunStore store;
    private const string SessionId = "discord-dm:20261130T1000";
    private int ownerCalls;
    private readonly List<TimeSpan> delays = [];
    private readonly ReplayMessage[] messages =
    [
        Owner(1, Dm, T0, "hi"),
        Emma(2, Dm, T0.AddSeconds(5), "hello"),
        Owner(3, Dm, T0.AddMinutes(10), "zq question"),
        Emma(4, Dm, T0.AddMinutes(10).AddSeconds(5), "zq answer"),
    ];

    public ReplayEvaluationRunnerTests()
    {
        this.store = new ReplayRunStore(this.dir, () => EvalProtection.Plaintext);
        this.llm.Complete = request => new LlmCompletionResult
        {
            Success = true,
            Content = this.Answer(request.Messages[0].Content!),
            Usage = new LlmTokenUsage { PromptTokens = 10, CompletionTokens = 5 },
        };
        var session = new ReplaySession("discord-dm:20261130T1000", ReplaySessionTypes.AiTopics, Dm, Dm, T0, T0.AddMinutes(10).AddSeconds(5), 2, 4);
        var points = ReplayPointBuilder.Number(ReplayPointBuilder.Build(session, this.messages, TimeSpan.FromMinutes(5), TimeZoneInfo.Utc), 120);
        this.store.Write(ReplayKinds.Sessions, "selected", new List<ReplaySession> { session });
        this.store.Write(ReplayKinds.Points, "all", points.ToList());
        this.store.WriteState(new ReplayRunState { RunId = "r1", Status = ReplayRunStatuses.Confirmed, BudgetUsd = 100, Points = points.Count, SessionIds = [session.Id] });
    }

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    // The simulated owner says one more thing, then finishes (per simulation: odd calls talk, even calls end).
    private string Answer(string system) =>
        system.Contains("keep an assistant's working memory", StringComparison.Ordinal) ? """{"ops":[]}"""
        : system.Contains("compare two candidate replies", StringComparison.Ordinal) ? AllA
        : system.Contains("check one reply", StringComparison.Ordinal) ? """{"blockConfusion":false,"overuse":false}"""
        : system.Contains("You play the owner", StringComparison.Ordinal)
            ? (Interlocked.Increment(ref this.ownerCalls) % 2 == 1 ? """{"message":"zq follow-up","done":false}""" : """{"message":null,"done":true}""")
        : string.Join("\n", DigestMerger.Headings.Select(h => h + "\n(none)"));

    private static LlmStreamChunk[] TextChunks() =>
        [new LlmStreamChunk { ContentDelta = "ok" }, new LlmStreamChunk { IsComplete = true, Usage = new LlmTokenUsage { PromptTokens = 10, CompletionTokens = 5 } }];

    private static LlmStreamChunk[] ToolCallChunks() =>
    [
        new LlmStreamChunk { ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "t1", Name = "timer_start", ArgumentsDelta = "{\"seconds\":90}" }] },
        new LlmStreamChunk { IsComplete = true, Usage = new LlmTokenUsage { PromptTokens = 10, CompletionTokens = 5 } },
    ];

    private Task RecordDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        lock (this.delays)
        {
            this.delays.Add(delay);
        }

        return Task.CompletedTask;
    }

    private ReplayEvaluationRunner Runner(ReplayKnowledgeBuilder? knowledge = null, ReplayOptions? options = null)
    {
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("claude-opus-5.5");
        models.MemoryModel.Returns("fast-model");
        models.ContextWindow.Returns(200_000);
        models.MaxOutputTokens.Returns(4096);
        var context = new ReplayRunnerContext(
            options ?? new ReplayOptions { Models = ["claude-opus-5.5"] },
            this.store,
            new ReplayCorpusReader(Store(this.messages)),
            knowledge ?? new ReplayKnowledgeBuilder(null, null),
            new ReplayRequestBuilder(ReplayRequestBuilderTests.Environment()),
            this.llm,
            models,
            _ => "anthropic",
            _ => new ReplayModelLimits(200_000, 4096),
            _ => [],
            client => new PrototypeReplayWorkingMemory(client, "fast-model", TimeZoneInfo.Utc),
            new ConversationCompactionConfig(),
            0.7,
            TimeZoneInfo.Utc,
            new FakeTimeProvider(T0.AddDays(1)))
        {
            DelayOverride = this.RecordDelayAsync,
        };
        return new ReplayEvaluationRunner(() => context, NullLogger<ReplayEvaluationRunner>.Instance);
    }

    private static EvaluationRun Run(TextWriter output, params string[] args) => new(args.Length == 0 ? ["run"] : args, output, EvalProtection.Plaintext, null);

    [Fact]
    public async Task RunAsync_TwoPoints_GeneratesChecksAndJudgesEverything_AndCompletes()
    {
        using var output = new StringWriter();

        var exit = await this.Runner().RunAsync(Run(output), CancellationToken.None);

        Assert.Equal(0, exit);
        var state = this.store.ReadState()!;
        Assert.Equal((ReplayRunStatuses.Completed, 8, 8, 8), (state.Status, state.Generated, state.HygieneChecked, state.Judged));
        Assert.Equal(8, this.store.ReadAll<ReplayGeneration>(ReplayKinds.Generations).Count);
        Assert.NotNull(this.store.Read<ReplayReport>(ReplayKinds.Report, "report"));
        Assert.Equal(8, this.store.Read<List<ReplayCalibrationItem>>(ReplayKinds.Calibration, "items")!.Count);
        Assert.DoesNotContain("hello", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("zq", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_FirstPoint_SeesNothingFromLaterTurns_AndWorkingMemoryRespectsTheLag()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);

        var first = this.llm.Streamed.Where(r => r.RequestId.StartsWith("replay-p0000-", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, first.Count);
        Assert.All(first, r => Assert.DoesNotContain(r.Messages, m => (m.Content ?? string.Empty).Contains("zq", StringComparison.Ordinal)));
        var memory = this.llm.Requests.Where(r => r.RequestId.StartsWith("replay-wm-", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, memory.Count);
        Assert.All(memory, r => Assert.DoesNotContain("zq", r.Messages[1].Content, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_PairJudgeEvidence_HoldsOnlyPrivateMessagesBeforeEachPoint()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);

        var pair = this.llm.Requests.Where(r => r.Messages[0].Content!.Contains("compare two candidate replies", StringComparison.Ordinal)).ToList();
        var first = pair.Where(r => r.Messages[1].Content!.Contains("<owner_message time=\"2026-11-30 10:00\">", StringComparison.Ordinal)).ToList();
        var second = pair.Where(r => r.Messages[1].Content!.Contains("<owner_message time=\"2026-11-30 10:10\">", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
        Assert.All(first, r => Assert.Contains("<evidence>\n(none)\n</evidence>", r.Messages[1].Content, StringComparison.Ordinal));
        Assert.All(second, r => Assert.Contains("[2026-11-30 10:00] discord-dm OWNER: hi", r.Messages[1].Content, StringComparison.Ordinal));
        Assert.All(second, r => Assert.DoesNotContain("zq answer", Section(r.Messages[1].Content!), StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_MemoriesChangedAfterTheSessionStart_AreCountedInTheRunRecord()
    {
        var memories = Substitute.For<IMemoryManagementService>();
        MemoryItem[] items =
        [
            new() { MemoryId = "m1", Title = "Gym plan", Content = "Day A", Tags = ["gym"], CreatedAt = T0.AddDays(-3), UpdatedAt = T0.AddDays(-2) },
            new() { MemoryId = "m2", Title = "Later title", Content = "Later content", Tags = ["gym"], CreatedAt = T0.AddDays(-3), UpdatedAt = T0.AddHours(1) },
        ];
        memories.ListAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new MemoryListResult { Items = call.ArgAt<int>(1) == 0 ? items : Array.Empty<MemoryItem>(), TotalCount = items.Length }));

        await this.Runner(new ReplayKnowledgeBuilder(memories, null)).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(1, this.store.ReadState()!.KnowledgeLaterTouched);
        Assert.Equal(1, this.store.Read<ReplayReport>(ReplayKinds.Report, "report")!.KnowledgeLaterTouched);
        Assert.All(this.llm.Streamed, r => Assert.DoesNotContain(r.Messages[0].Content!, "Later title", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_BudgetReached_StopsResumably_AndResumeDoesNotRegenerate()
    {
        var state = this.store.ReadState()!;
        state.BudgetUsd = 0.000001;
        this.store.WriteState(state);

        Assert.Equal(ReplayEvaluationRunner.ExitBudget, await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None));
        state = this.store.ReadState()!;
        Assert.Equal((ReplayRunStatuses.Stopped, 1), (state.Status, state.Generated));

        state.BudgetUsd = 100;
        this.store.WriteState(state);
        Assert.Equal(0, await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None));
        Assert.Equal(8, this.llm.Streamed.Count);
    }

    [Fact]
    public async Task Simulate_AfterACompletedRun_PlaysTheOwnerPerConfiguration_AndReportsSummariesOnly()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);
        var before = this.llm.Streamed.Count;
        using var output = new StringWriter();

        var exit = await this.Runner().RunAsync(Run(output, "simulate", SessionId), CancellationToken.None);

        Assert.Equal(0, exit);
        var simulations = this.store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations);
        Assert.Equal(4, simulations.Count);
        Assert.All(simulations, s => Assert.Equal(
            (2, ReplaySimulationStops.OwnerDone, "hi", "zq follow-up", "ok"),
            (s.Turns.Count, s.StopReason, s.Turns[0].OwnerMessage, s.Turns[1].OwnerMessage, s.Turns[1].Reply)));
        Assert.All(simulations, s => Assert.True(s.CostUsd > 0));
        Assert.Equal(8, this.llm.Streamed.Count - before);
        Assert.Equal(4, this.store.Read<ReplayReport>(ReplayKinds.Report, "report")!.Simulations!.Count);
        Assert.Equal(ReplayRunStatuses.Completed, this.store.ReadState()!.Status);
        Assert.DoesNotContain("zq", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hello", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Simulate_AToolCall_IsAnsweredByAStub_NeverExecuted()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);
        this.llm.Stream = request => request.RequestId.Contains("-sim00-", StringComparison.Ordinal) && request.Messages[^1].Role != "tool"
            ? ToolCallChunks()
            : TextChunks();

        await this.Runner().RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None);

        var answered = this.llm.Streamed.Where(r => r.Messages[^1].Role == "tool").ToList();
        Assert.Equal(4, answered.Count);
        Assert.All(answered, r => Assert.Equal(ReplaySimulator.UnavailableResult, r.Messages[^1].Content));
        Assert.All(answered, r => Assert.Equal(("timer_start", r.Messages[^1].ToolCallId), (r.Messages[^2].ToolCalls!.Single().Name, r.Messages[^2].ToolCalls!.Single().Id)));
        Assert.All(this.store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations), s => Assert.Equal(
            ("timer_start", 1, "ok"),
            (s.Turns[0].ToolCalls.Single().Name, s.Turns[0].ToolRounds, s.Turns[0].Reply)));
    }

    [Fact]
    public async Task Simulate_BeforeTheRunCompleted_IsRefused()
    {
        Assert.Equal(ReplayEvaluationRunner.ExitRefused, await this.Runner().RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None));
        Assert.Empty(this.store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations));
    }

    [Fact]
    public async Task Simulate_TransientGenerationFailure_StopsResumably_NothingStored()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);
        this.llm.Stream = _ => [new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body" }];

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitProvider, exit);
        Assert.Equal(ReplayRunStatuses.Completed, this.store.ReadState()!.Status);
        Assert.Empty(this.store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations));
    }

    [Fact]
    public async Task Simulate_StoppedByATransientFailure_IsNonDestructive_SimulateAgainFinishes()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);
        this.llm.Stream = _ => [new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body" }];

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitProvider, exit);
        var state = this.store.ReadState()!;
        Assert.Equal(ReplayRunStatuses.Completed, state.Status);
        Assert.Contains("simulate again", state.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Resume", state.Message, StringComparison.Ordinal);

        this.llm.Stream = _ => TextChunks();
        Assert.Equal(0, await this.Runner().RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None));
        Assert.Equal(4, this.store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations).Count);
        Assert.Equal(ReplayRunStatuses.Completed, this.store.ReadState()!.Status);
    }

    [Fact]
    public async Task Simulate_StoppedByTheBudget_IsNonDestructive_FinishedSimulationsAreKept()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);
        var state = this.store.ReadState()!;
        state.BudgetUsd = state.SpentUsd;
        this.store.WriteState(state);

        var exit = await this.Runner().RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitBudget, exit);
        state = this.store.ReadState()!;
        Assert.Equal(ReplayRunStatuses.Completed, state.Status);
        Assert.Contains("budget", state.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("simulate again", state.Message, StringComparison.OrdinalIgnoreCase);

        state.BudgetUsd = 100;
        this.store.WriteState(state);
        Assert.Equal(0, await this.Runner().RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None));
        Assert.Equal(4, this.store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations).Count);
    }

    [Fact]
    public async Task Simulate_AWorkingMemoryProviderFailure_StopsResumably_AndLeavesTheRunCompleted()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);
        var answer = this.llm.Complete;
        this.llm.Complete = request => (request.Messages[0].Content ?? string.Empty).Contains("keep an assistant's working memory", StringComparison.Ordinal)
            ? new LlmCompletionResult { Success = false, ErrorCode = "500" }
            : answer(request);

        var exit = await this.Runner().RunAsync(Run(new StringWriter(), "simulate", SessionId), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitProvider, exit);
        Assert.Equal(ReplayRunStatuses.Completed, this.store.ReadState()!.Status);
        Assert.Equal(["S0@claude-opus-5.5"], this.store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations).Select(s => s.ConfigurationId));
    }

    [Fact]
    public async Task Simulate_Cancelled_IsNonDestructive()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        this.llm.Stream = _ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this.Runner().RunAsync(Run(new StringWriter(), "simulate", SessionId), cts.Token));

        var state = this.store.ReadState()!;
        Assert.Equal(ReplayRunStatuses.Completed, state.Status);
        Assert.Contains("simulate again", state.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_ConfirmedWithAnotherWorkingMemory_IsRefused_TheSameOneIsReported()
    {
        var state = this.store.ReadState()!;
        state.WorkingMemoryImplementation = ReplayWorkingMemoryImplementations.Prototype;
        this.store.WriteState(state);

        Assert.Equal(ReplayEvaluationRunner.ExitRefused, await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None));

        state.WorkingMemoryImplementation = ReplayWorkingMemoryImplementations.Real;
        this.store.WriteState(state);
        Assert.Equal(0, await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None));
        Assert.Equal(ReplayWorkingMemoryImplementations.Real, this.store.Read<ReplayReport>(ReplayKinds.Report, "report")!.WorkingMemoryImplementation);
    }

    [Fact]
    public async Task RunAsync_WithoutAnEventLog_TheLimitationNamesTheSessionsWithMessageLinesOnly()
    {
        await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None);

        var report = this.store.Read<ReplayReport>(ReplayKinds.Report, "report")!;
        Assert.Equal([SessionId], this.store.ReadState()!.SessionsWithoutEventLines);
        Assert.Contains(report.Limitations, l => l.StartsWith("1 of 1 sessions have no tool-result or delivery events", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_UnknownCommand_IsRefusedAndLeavesTheStatusAlone()
    {
        var state = this.store.ReadState()!;
        state.Status = ReplayRunStatuses.Completed;
        this.store.WriteState(state);

        var exit = await this.Runner().RunAsync(Run(new StringWriter(), "frobnicate"), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitRefused, exit);
        Assert.Equal(ReplayRunStatuses.Completed, this.store.ReadState()!.Status);
    }

    [Theory]
    [InlineData("HTTP 529")]
    [InlineData("HTTP 429")]
    [InlineData("transport error")]
    public async Task RunAsync_TransientGenerationFailure_StopsResumably_NothingPersisted(string label)
    {
        this.llm.Stream = _ => [new LlmStreamChunk { ErrorMessage = label.StartsWith("HTTP", StringComparison.Ordinal) ? label + " overloaded: body" : "connection reset" }];

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitProvider, exit);
        var state = this.store.ReadState()!;
        Assert.Equal((ReplayRunStatuses.Stopped, 0), (state.Status, state.Generated));
        Assert.Empty(this.store.ReadAll<ReplayGeneration>(ReplayKinds.Generations));
        Assert.Contains(label, state.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("overloaded", state.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_GenerationFailsOnceTransiently_IsRetriedAfterFiveSeconds_AndTheRunCompletes()
    {
        var failures = 1;
        this.llm.Stream = _ => Interlocked.Decrement(ref failures) >= 0 ? new[] { new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body" } } : TextChunks();

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(8, this.store.ReadState()!.Generated);
        Assert.Equal([TimeSpan.FromSeconds(5)], this.delays);
    }

    [Fact]
    public async Task RunAsync_GenerationFailsOnEveryRetry_StopsResumablyAfterFiveTwentyAndSixtySeconds()
    {
        this.llm.Stream = _ => [new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body" }];

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitProvider, exit);
        Assert.Equal(ReplayRunStatuses.Stopped, this.store.ReadState()!.Status);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60)], this.delays);
    }

    [Theory]
    [InlineData("compare two candidate replies")]
    [InlineData("check one reply")]
    public async Task RunAsync_JudgeOrHygieneProviderFailsOnce_IsRetried_AndTheRunCompletes(string prompt)
    {
        var failures = 1;
        var answer = this.llm.Complete;
        this.llm.Complete = request => (request.Messages[0].Content ?? string.Empty).Contains(prompt, StringComparison.Ordinal) && Interlocked.Decrement(ref failures) >= 0
            ? new LlmCompletionResult { Success = false, ErrorMessage = "HTTP 529 overloaded" }
            : answer(request);

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(0, exit);
        var state = this.store.ReadState()!;
        Assert.Equal((8, 8), (state.Judged, state.HygieneChecked));
        Assert.Contains(TimeSpan.FromSeconds(5), this.delays);
    }

    [Fact]
    public async Task RunAsync_JudgeProviderRejectsTheRequest_IsNotRetried_AndTheRunStopsResumably()
    {
        var answer = this.llm.Complete;
        this.llm.Complete = request => (request.Messages[0].Content ?? string.Empty).Contains("compare two candidate replies", StringComparison.Ordinal)
            ? new LlmCompletionResult { Success = false, ErrorMessage = "HTTP 400 bad request" }
            : answer(request);

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitProvider, exit);
        Assert.Equal(ReplayRunStatuses.Stopped, this.store.ReadState()!.Status);
        Assert.DoesNotContain(TimeSpan.FromSeconds(5), this.delays);
        Assert.DoesNotContain(TimeSpan.FromSeconds(20), this.delays);
    }

    [Fact]
    public async Task RunAsync_DataCausedGenerationFailure_IsStoredAsAnErrorAndTheRunContinues()
    {
        this.llm.Stream = _ => [new LlmStreamChunk { ErrorMessage = "HTTP 400 prompt is too long" }];

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(0, exit);
        var generations = this.store.ReadAll<ReplayGeneration>(ReplayKinds.Generations);
        Assert.Equal(8, generations.Count);
        Assert.All(generations, g => Assert.Equal("HTTP 400", g.Error));
    }

    [Fact]
    public async Task RunAsync_NotConfirmed_IsRefused()
    {
        this.store.WriteState(new ReplayRunState { RunId = "r1", Status = ReplayRunStatuses.None });

        Assert.Equal(ReplayEvaluationRunner.ExitRefused, await this.Runner().RunAsync(Run(new StringWriter()), CancellationToken.None));
    }

    private static string Section(string text)
    {
        var start = text.IndexOf("<evidence>", StringComparison.Ordinal);
        var end = text.IndexOf("</evidence>", StringComparison.Ordinal);
        return text[start..end];
    }
}
