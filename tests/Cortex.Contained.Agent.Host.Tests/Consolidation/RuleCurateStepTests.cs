using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class RuleCurateStepTests : IAsyncDisposable, IAsyncLifetime
{
    private const string AddTip = """{"rationale":"Owner corrected 12-hour times twice.","ops":[{"op":"add","afterHeading":"Tips","text":"- Prefer 24-hour times"}]}""";
    private readonly TempMessageStore db = new();
    private readonly InMemoryRuleTargetFiles files = new();
    private readonly IRefTrust trust = Substitute.For<IRefTrust>();
    private readonly ScriptedLlm llm = new();
    private readonly IEventLog log = Substitute.For<IEventLog>();
    private readonly List<EventDraft> drafts = [];
    private readonly ConsolidationOptions options = new();
    private RefOrigin origin = RefOrigin.Owner;
    private string? externalRef;
    private string curatorAnswer = AddTip;

    public RuleCurateStepTests()
    {
        this.files.Files[RuleTargets.SelfNotes] = LineOpApplierTests.Notes;
        this.trust.ClassifyAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<RefOrigin>)call.Arg<IReadOnlyCollection<string>>().Select(reference => reference == this.externalRef ? RefOrigin.External : this.origin).ToList());
        this.llm.Answer((system, _) => system.StartsWith(ReviewPrompts.CuratorMarker, StringComparison.Ordinal) ? this.curatorAnswer : null);
        this.log.AppendAsync(Arg.Do<EventDraft>(this.drafts.Add), Arg.Any<CancellationToken>()).Returns("ev_1");
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.db.DisposeAsync();

    private ConsolidationEventRecorder Recorder() =>
        new(this.log, ConsolidationTestKit.Time(30, 4), NullLogger<ConsolidationEventRecorder>.Instance);

    private RuleProposalApplier Applier() =>
        new(this.db.Store, this.files, this.Recorder(), ConsolidationTestKit.Time(30, 4), NullLogger<RuleProposalApplier>.Instance);

    private RuleCurateStep Step(RuleProposalApplier applier)
    {
        var models = Substitute.For<IModelProvider>();
        models.MemoryModel.Returns("memory-model");
        return new RuleCurateStep(
            this.db.Store,
            this.files,
            this.trust,
            applier,
            new ConsolidationLlm(this.llm, models, () => this.options, NullLogger<ConsolidationLlm>.Instance),
            () => this.options,
            this.Recorder(),
            ConsolidationTestKit.Time(30, 4),
            NullLogger<RuleCurateStep>.Instance);
    }

    private StepContext Context(FakeActivity activity, string? cursor = null, long runId = 7) => new(
        runId,
        new DateOnly(2026, 11, 29),
        cursor,
        LlmBudget.For(this.options),
        activity,
        ConsolidationTestKit.Clock(ConsolidationTestKit.Time(30, 4)),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    private Task SeedLessonAsync(string target = RuleTargets.SelfNotes) =>
        this.db.Store.AddLessonsAsync([RuleProposalStoreTests.Lesson(refs: ["msg:1"]) with { Target = target }], CancellationToken.None);

    private async Task<StepResult> RunAsync(FakeActivity? busy = null, string? cursor = null, long runId = 7)
    {
        using var activity = busy ?? new FakeActivity();
        using var applier = this.Applier();
        return await this.Step(applier).RunAsync(this.Context(activity, cursor, runId), CancellationToken.None);
    }

    [Fact]
    public async Task LowRiskAdd_IsAPendingProposal_ByDefault()
    {
        await this.SeedLessonAsync();

        var result = await this.RunAsync();

        Assert.Equal(StepStatus.Done, result.Status);
        var proposal = Assert.Single(await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None));
        Assert.Equal(ProposalRiskLevels.Low, proposal.Risk);
        Assert.Equal(["msg:1"], proposal.EvidenceRefs);
        Assert.Equal("nightly:7", proposal.RunId);
        Assert.Equal(LineOpApplierTests.Notes, this.files.Files[RuleTargets.SelfNotes]);
        Assert.Empty(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None));
        Assert.Equal(EventTypes.RuleProposed, Assert.Single(this.drafts).Type);
        Assert.Contains("   5| - Use metric units", this.llm.Requests[0].Messages[1].Content!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoApplyLowRisk_WritesIt()
    {
        this.options.AutoApplyLowRisk = true;
        await this.SeedLessonAsync();

        await this.RunAsync();

        Assert.Contains("- Prefer 24-hour times", this.files.Files[RuleTargets.SelfNotes], StringComparison.Ordinal);
        Assert.Equal(RuleProposalStates.AutoApplied, Assert.Single(await this.db.Store.ListDecidedProposalsAsync(10, CancellationToken.None)).State);
    }

    [Fact]
    public async Task ModalLine_IsHigh_AndNeverAutoApplied()
    {
        this.options.AutoApplyLowRisk = true;
        this.curatorAnswer = AddTip.Replace("- Prefer 24-hour times", "- NEVER use 12-hour times", StringComparison.Ordinal);
        await this.SeedLessonAsync();

        await this.RunAsync();

        var proposal = Assert.Single(await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None));
        Assert.True(proposal.Factors.Modal);
        Assert.Equal(ProposalRiskLevels.High, proposal.Risk);
        Assert.Equal(LineOpApplierTests.Notes, this.files.Files[RuleTargets.SelfNotes]);
    }

    [Fact]
    public async Task ExternalEvidence_IsHigh()
    {
        this.origin = RefOrigin.External;
        await this.SeedLessonAsync();

        await this.RunAsync();

        Assert.True(Assert.Single(await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None)).Factors.External);
    }

    [Fact]
    public async Task StaleReplace_IsDropped_AndNoProposalIsMade()
    {
        this.curatorAnswer = """{"rationale":"x","ops":[{"op":"replace","line":2,"oldText":"- Be short","newText":"- Be concise"}]}""";
        await this.SeedLessonAsync();

        var result = await this.RunAsync();

        Assert.Equal(1, result.Counts["dropped_precondition"]);
        Assert.Equal(1, result.Counts["no_change"]);
        Assert.Empty(await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None));
        Assert.Empty(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OpCap_AppliesAcrossTargets_AndLeavesLaterLessonsOpen()
    {
        this.options.MaxOpsPerNight = 1;
        this.files.Files[RuleTargets.Skill("weather")] = "## Tips\n- Look outside";
        await this.SeedLessonAsync();
        await this.SeedLessonAsync(RuleTargets.Skill("weather"));

        var result = await this.RunAsync();

        Assert.Single(this.llm.Requests);
        Assert.Equal(1, result.Counts["op_cap_reached"]);
        Assert.Equal(RuleTargets.Skill("weather"), Assert.Single(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None)).Target);
    }

    [Fact]
    public async Task Busy_PausesBeforeTheCall_AndKeepsTheLessonsOpen()
    {
        await this.SeedLessonAsync();

        var result = await this.RunAsync(new FakeActivity { Reason = BusyReason.TurnInFlight });

        Assert.Equal(StepStatus.Paused, result.Status);
        Assert.Equal("7|0|self-notes", result.Cursor);
        Assert.Single(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task LessonFromMixedContent_IsHigh_EvenWithOwnerRefs()
    {
        this.options.AutoApplyLowRisk = true;
        await this.db.Store.AddLessonsAsync([RuleProposalStoreTests.Lesson(refs: ["msg:1"]) with { External = true }], CancellationToken.None);

        await this.RunAsync();

        var proposal = Assert.Single(await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None));
        Assert.True(proposal.Factors.External);
        Assert.Equal(LineOpApplierTests.Notes, this.files.Files[RuleTargets.SelfNotes]);
    }

    [Fact]
    public async Task EveryRef_IsClassifiedAndStored_NotJustTheFirstTwenty()
    {
        string[] refs = [.. Enumerable.Range(1, 25).Select(i => $"msg:{i}")];
        this.externalRef = "msg:25";
        await this.db.Store.AddLessonsAsync([RuleProposalStoreTests.Lesson(refs: refs)], CancellationToken.None);

        await this.RunAsync();

        var proposal = Assert.Single(await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None));
        Assert.Equal(25, proposal.EvidenceRefs.Count);
        Assert.True(proposal.Factors.External);
    }

    [Fact]
    public async Task PausedAfterOneOfThreeTargets_ResumesWithTheRemainingTwo()
    {
        this.files.Files[RuleTargets.Skill("alpha")] = "## Tips\n- Look outside";
        this.files.Files[RuleTargets.Skill("beta")] = "## Tips\n- Look inside";
        await this.SeedLessonAsync();
        await this.SeedLessonAsync(RuleTargets.Skill("alpha"));
        await this.SeedLessonAsync(RuleTargets.Skill("beta"));
        using var pausing = new FakeActivity();
        pausing.Script.Enqueue(BusyReason.None);
        pausing.Script.Enqueue(BusyReason.TurnInFlight);

        var first = await this.RunAsync(pausing);
        var second = await this.RunAsync(cursor: first.Cursor);

        Assert.Equal(StepStatus.Paused, first.Status);
        Assert.Equal(StepStatus.Done, second.Status);
        Assert.Equal(3, this.llm.Requests.Count);
        Assert.Empty(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None));
        Assert.Equal(3, (await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None)).Count);
    }

    [Theory]
    [InlineData("1|0")]
    [InlineData("6|1|self-notes")]
    public async Task CursorFromAnEarlierNight_DoesNotChargeTheOpCap(string cursor)
    {
        this.options.MaxOpsPerNight = 1;
        await this.SeedLessonAsync();

        var result = await this.RunAsync(cursor: cursor);

        Assert.Single(this.llm.Requests);
        Assert.Equal(1, result.Counts["proposals"]);
    }
}