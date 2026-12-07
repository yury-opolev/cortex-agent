using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ProposalExpiryHookTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly TempMessageStore db = new();
    private readonly IEventLog log = Substitute.For<IEventLog>();
    private readonly List<EventDraft> drafts = [];

    public ProposalExpiryHookTests() =>
        this.log.AppendAsync(Arg.Do<EventDraft>(this.drafts.Add), Arg.Any<CancellationToken>()).Returns("ev_1");

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.db.DisposeAsync();

    [Fact]
    public async Task OldPendingProposals_Expire_AndOldLessonsArePruned()
    {
        var old = RuleProposalStoreTests.Proposal(createdAt: ConsolidationTestKit.Local(10, 4));
        var fresh = RuleProposalStoreTests.Proposal(createdAt: ConsolidationTestKit.Local(29, 4));
        await this.db.Store.AddProposalAsync(old, CancellationToken.None);
        await this.db.Store.AddProposalAsync(fresh, CancellationToken.None);
        await this.db.Store.AddLessonsAsync([RuleProposalStoreTests.Lesson(createdAt: ConsolidationTestKit.Local(1, 4)), RuleProposalStoreTests.Lesson()], CancellationToken.None);
        var time = ConsolidationTestKit.Time(30, 4);
        var hook = new ProposalExpiryHook(this.db.Store, () => new ConsolidationOptions(), new ConsolidationEventRecorder(this.log, time, NullLogger<ConsolidationEventRecorder>.Instance), time);

        var expired = await hook.RunAsync(new DateOnly(2026, 11, 29), CancellationToken.None);

        Assert.Equal(1, expired);
        Assert.Equal(RuleProposalStates.Expired, (await this.db.Store.GetProposalAsync(old.Id, CancellationToken.None))!.State);
        Assert.Equal(RuleProposalStates.Pending, (await this.db.Store.GetProposalAsync(fresh.Id, CancellationToken.None))!.State);
        var draft = Assert.Single(this.drafts);
        Assert.Equal(EventTypes.RuleProposalDecided, draft.Type);
        Assert.Equal("expiry", draft.Payload["by"]!.GetValue<string>());
        Assert.Single(await this.db.Store.ListOpenLessonsAsync(CancellationToken.None));
    }
}
