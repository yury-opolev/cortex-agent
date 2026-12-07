using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class RuleProposalApplierTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly TempMessageStore db = new();
    private readonly InMemoryRuleTargetFiles files = new();
    private readonly IEventLog log = Substitute.For<IEventLog>();
    private readonly List<EventDraft> drafts = [];

    public RuleProposalApplierTests()
    {
        this.files.Files[RuleTargets.SelfNotes] = LineOpApplierTests.Notes;
        this.log.AppendAsync(Arg.Do<EventDraft>(this.drafts.Add), Arg.Any<CancellationToken>()).Returns("ev_1");
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.db.DisposeAsync();

    private RuleProposalApplier Applier()
    {
        var time = ConsolidationTestKit.Time(30, 9);
        return new RuleProposalApplier(
            this.db.Store,
            this.files,
            new ConsolidationEventRecorder(this.log, time, NullLogger<ConsolidationEventRecorder>.Instance),
            time,
            NullLogger<RuleProposalApplier>.Instance);
    }

    private async Task<RuleProposal> PendingAsync()
    {
        var proposal = RuleProposalStoreTests.Proposal(refs: ["msg:1"]);
        await this.db.Store.AddProposalAsync(proposal, CancellationToken.None);
        return proposal;
    }

    [Fact]
    public async Task Approve_WritesTheOps_AndRecordsDecisionAndApply()
    {
        var proposal = await this.PendingAsync();
        using var applier = this.Applier();

        Assert.Equal(ProposalDecisionOutcome.Applied, await applier.ApproveAsync(proposal.Id, auto: false, CancellationToken.None));

        Assert.Contains("- Prefer 24-hour times", this.files.Files[RuleTargets.SelfNotes], StringComparison.Ordinal);
        var stored = await this.db.Store.GetProposalAsync(proposal.Id, CancellationToken.None);
        Assert.Equal(RuleProposalStates.Applied, stored!.State);
        Assert.Equal("owner", stored.DecidedBy);
        Assert.Equal([EventTypes.RuleProposalDecided, EventTypes.RuleApplied], this.drafts.Select(d => d.Type));
        Assert.False(this.drafts[1].Payload["auto"]!.GetValue<bool>());
        Assert.DoesNotContain("24-hour", string.Concat(this.drafts.Select(d => d.Payload.ToJsonString())), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approve_FileChangedMeanwhile_IsStale_AndLeavesTheFile()
    {
        var proposal = await this.PendingAsync();
        this.files.Files[RuleTargets.SelfNotes] = "## Rules\n- Be brief";
        using var applier = this.Applier();

        Assert.Equal(ProposalDecisionOutcome.Stale, await applier.ApproveAsync(proposal.Id, auto: false, CancellationToken.None));

        Assert.Equal("## Rules\n- Be brief", this.files.Files[RuleTargets.SelfNotes]);
        Assert.Equal(RuleProposalStates.Stale, (await this.db.Store.GetProposalAsync(proposal.Id, CancellationToken.None))!.State);
        Assert.Equal("stale", Assert.Single(this.drafts).Payload["by"]!.GetValue<string>());
    }

    [Fact]
    public async Task Reject_IsRememberedForTheCurator()
    {
        var proposal = await this.PendingAsync();
        using var applier = this.Applier();

        Assert.Equal(ProposalDecisionOutcome.Rejected, await applier.RejectAsync(proposal.Id, CancellationToken.None));

        Assert.Equal(LineOpApplierTests.Notes, this.files.Files[RuleTargets.SelfNotes]);
        Assert.Single(await this.db.Store.ListRejectedSinceAsync(ConsolidationTestKit.Local(1, 0), CancellationToken.None));
    }

    [Fact]
    public async Task SecondDecision_IsNotPending_AndUnknownIsNotFound()
    {
        var proposal = await this.PendingAsync();
        using var applier = this.Applier();
        await applier.ApproveAsync(proposal.Id, auto: false, CancellationToken.None);

        Assert.Equal(ProposalDecisionOutcome.NotPending, await applier.RejectAsync(proposal.Id, CancellationToken.None));
        Assert.Equal(ProposalDecisionOutcome.NotFound, await applier.ApproveAsync(EventIds.NewProposalId(), auto: false, CancellationToken.None));
    }

    [Fact]
    public async Task AutoApproval_IsMarkedAuto()
    {
        var proposal = await this.PendingAsync();
        using var applier = this.Applier();

        await applier.ApproveAsync(proposal.Id, auto: true, CancellationToken.None);

        var stored = await this.db.Store.GetProposalAsync(proposal.Id, CancellationToken.None);
        Assert.Equal(RuleProposalStates.AutoApplied, stored!.State);
        Assert.Equal("auto", stored.DecidedBy);
        Assert.True(this.drafts[1].Payload["auto"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Approve_CancelledAfterTheWrite_StillRecordsTheDecision_SoItCannotApplyTwice()
    {
        var proposal = await this.PendingAsync();
        using var cts = new CancellationTokenSource();
        var current = LineOpApplierTests.Notes;
        var files = Substitute.For<IRuleTargetFiles>();
        files.Read(RuleTargets.SelfNotes).Returns(_ => current);
        files.Write(RuleTargets.SelfNotes, Arg.Any<string>()).Returns(call =>
        {
            current = call.ArgAt<string>(1);
            cts.Cancel();
            return true;
        });
        var time = ConsolidationTestKit.Time(30, 9);
        using var applier = new RuleProposalApplier(
            this.db.Store,
            files,
            new ConsolidationEventRecorder(this.log, time, NullLogger<ConsolidationEventRecorder>.Instance),
            time,
            NullLogger<RuleProposalApplier>.Instance);

        var outcome = await applier.ApproveAsync(proposal.Id, auto: false, cts.Token);

        Assert.Equal(ProposalDecisionOutcome.Applied, outcome);
        Assert.Equal(RuleProposalStates.Applied, (await this.db.Store.GetProposalAsync(proposal.Id, CancellationToken.None))!.State);
        Assert.Equal(ProposalDecisionOutcome.NotPending, await applier.ApproveAsync(proposal.Id, auto: false, CancellationToken.None));
    }
}