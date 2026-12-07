using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class RuleProposalStoreTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly TempMessageStore db = new();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.db.DisposeAsync();

    internal static RuleProposal Proposal(string state = RuleProposalStates.Pending, DateTimeOffset? createdAt = null, params string[] refs) => new()
    {
        Id = EventIds.NewProposalId(),
        RunId = "nightly:7",
        Target = RuleTargets.SelfNotes,
        Ops = [new LineOp(LineOpKinds.Add) { AfterHeading = "Tips", NewText = "- Prefer 24-hour times" }],
        Rationale = "The owner corrected 12-hour times twice.",
        EvidenceRefs = refs,
        Risk = ProposalRiskLevels.Low,
        Factors = new ProposalRiskFactors(false, false, false, false, false),
        BaseHash = "base",
        TextHash = "text",
        OpHashes = ["h1"],
        State = state,
        CreatedAt = createdAt ?? ConsolidationTestKit.Local(30, 4),
    };

    internal static RuleLesson Lesson(DateTimeOffset? createdAt = null, params string[] refs) => new()
    {
        Id = EventIds.NewLessonId(),
        RunId = "nightly:7",
        TargetDate = new DateOnly(2026, 11, 29),
        Kind = LessonKinds.OwnerCorrection,
        Target = RuleTargets.SelfNotes,
        Text = "Use 24-hour times.",
        Refs = refs,
        CreatedAt = createdAt ?? ConsolidationTestKit.Local(30, 4),
    };

    [Fact]
    public async Task AddThenGet_RoundTripsEveryField()
    {
        var proposal = Proposal(refs: ["msg:1", "ev_2"]);
        await this.db.Store.AddProposalAsync(proposal, CancellationToken.None);

        var stored = await this.db.Store.GetProposalAsync(proposal.Id, CancellationToken.None);

        Assert.NotNull(stored);
        Assert.Equal(proposal.Ops, stored.Ops);
        Assert.Equal(proposal.EvidenceRefs, stored.EvidenceRefs);
        Assert.Equal(proposal.Factors, stored.Factors);
        Assert.Equal(proposal.OpHashes, stored.OpHashes);
        Assert.Equal(proposal.CreatedAt, stored.CreatedAt);
        Assert.Equal(proposal.Rationale, stored.Rationale);
    }

    [Fact]
    public async Task ListAndCountPending_NewestFirst()
    {
        var older = Proposal(createdAt: ConsolidationTestKit.Local(29, 4));
        var newer = Proposal(createdAt: ConsolidationTestKit.Local(30, 4));
        await this.db.Store.AddProposalAsync(older, CancellationToken.None);
        await this.db.Store.AddProposalAsync(newer, CancellationToken.None);
        await this.db.Store.AddProposalAsync(Proposal(state: RuleProposalStates.Rejected), CancellationToken.None);

        var pending = await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None);

        Assert.Equal([newer.Id, older.Id], pending.Select(p => p.Id));
        Assert.Equal(2, await this.db.Store.CountPendingProposalsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Decide_OnlyMovesPendingProposals()
    {
        var proposal = Proposal();
        await this.db.Store.AddProposalAsync(proposal, CancellationToken.None);

        Assert.True(await this.db.Store.DecideProposalAsync(proposal.Id, RuleProposalStates.Rejected, "owner", ConsolidationTestKit.Local(30, 9), CancellationToken.None));
        Assert.False(await this.db.Store.DecideProposalAsync(proposal.Id, RuleProposalStates.Applied, "owner", ConsolidationTestKit.Local(30, 10), CancellationToken.None));

        var stored = await this.db.Store.GetProposalAsync(proposal.Id, CancellationToken.None);
        Assert.Equal(RuleProposalStates.Rejected, stored!.State);
        Assert.Equal("owner", stored.DecidedBy);
        Assert.Single(await this.db.Store.ListRejectedSinceAsync(ConsolidationTestKit.Local(1, 0), CancellationToken.None));
        Assert.Single(await this.db.Store.ListDecidedProposalsAsync(20, CancellationToken.None));
    }

    [Fact]
    public async Task ExpirePending_ExpiresOnlyOldOnes()
    {
        var old = Proposal(createdAt: ConsolidationTestKit.Local(10, 4));
        var fresh = Proposal(createdAt: ConsolidationTestKit.Local(29, 4));
        await this.db.Store.AddProposalAsync(old, CancellationToken.None);
        await this.db.Store.AddProposalAsync(fresh, CancellationToken.None);

        var expired = await this.db.Store.ExpirePendingAsync(ConsolidationTestKit.Local(16, 4), ConsolidationTestKit.Local(30, 4), CancellationToken.None);

        Assert.Equal([old.Id], expired);
        Assert.Equal("expiry", (await this.db.Store.GetProposalAsync(old.Id, CancellationToken.None))!.DecidedBy);
    }

    [Fact]
    public async Task Lessons_AddListConsumeAndPrune()
    {
        var oldLesson = Lesson(createdAt: ConsolidationTestKit.Local(1, 4));
        var lesson = Lesson(refs: ["msg:1"]);
        await this.db.Store.AddLessonsAsync([oldLesson, lesson], CancellationToken.None);

        Assert.Equal(2, (await this.db.Store.ListOpenLessonsAsync(CancellationToken.None)).Count);
        await this.db.Store.MarkLessonsConsumedAsync([oldLesson.Id], ConsolidationTestKit.Local(30, 5), CancellationToken.None);
        var open = Assert.Single(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None));
        Assert.Equal(["msg:1"], open.Refs);
        Assert.Equal(1, await this.db.Store.PruneLessonsAsync(ConsolidationTestKit.Local(10, 0), CancellationToken.None));
    }

    [Fact]
    public async Task Purge_DeletesPendingProposalsAndLessonsCitingAnErasedMessage_AndBlanksDecidedOnes()
    {
        var erased = await this.db.Store.SaveMessageAsync("owner", "discord-dm", "user", "use 24h", ConsolidationTestKit.Local(29, 9));
        var kept = await this.db.Store.SaveMessageAsync("owner", "webchat-default", "user", "hello", ConsolidationTestKit.Local(29, 10));
        var pending = Proposal(refs: [$"msg:{erased}"]);
        var rejected = Proposal(state: RuleProposalStates.Rejected, refs: [$"msg:{erased}"]);
        var unrelated = Proposal(refs: [$"msg:{kept}"]);
        foreach (var proposal in new[] { pending, rejected, unrelated })
        {
            await this.db.Store.AddProposalAsync(proposal, CancellationToken.None);
        }

        await this.db.Store.AddLessonsAsync([Lesson(refs: [$"msg:{erased}"]), Lesson(refs: [$"msg:{kept}"])], CancellationToken.None);

        await this.db.Store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        Assert.Null(await this.db.Store.GetProposalAsync(pending.Id, CancellationToken.None));
        var blanked = await this.db.Store.GetProposalAsync(rejected.Id, CancellationToken.None);
        Assert.Equal(string.Empty, blanked!.Rationale);
        Assert.Empty(blanked.Ops);
        Assert.Equal(["h1"], blanked.OpHashes);
        Assert.NotNull(await this.db.Store.GetProposalAsync(unrelated.Id, CancellationToken.None));
        Assert.Equal([$"msg:{kept}"], Assert.Single(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None)).Refs);
    }
}
