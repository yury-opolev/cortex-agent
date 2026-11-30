using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class ProposalsProjectionTests
{
    private readonly IRuleProposalStore store = Substitute.For<IRuleProposalStore>();

    [Fact]
    public async Task Render_PendingProposals_OneLineTheAgentCannotAct()
    {
        this.store.CountPendingProposalsAsync(Arg.Any<CancellationToken>()).Returns(2);

        var section = await new ProposalsProjection(this.store).RenderAsync(StateTestKit.Context(), 160, CancellationToken.None);

        Assert.Equal("proposals", section!.Name);
        Assert.Equal("2 rule changes waiting for owner approval (Bridge → Settings); you cannot apply them", section.Body);
    }

    [Fact]
    public async Task Render_OneProposal_Singular()
    {
        this.store.CountPendingProposalsAsync(Arg.Any<CancellationToken>()).Returns(1);

        var section = await new ProposalsProjection(this.store).RenderAsync(StateTestKit.Context(), 160, CancellationToken.None);

        Assert.StartsWith("1 rule change waiting", section!.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Render_NoneWaiting_Nothing()
    {
        this.store.CountPendingProposalsAsync(Arg.Any<CancellationToken>()).Returns(0);

        Assert.Null(await new ProposalsProjection(this.store).RenderAsync(StateTestKit.Context(), 160, CancellationToken.None));
    }

    [Fact]
    public async Task Render_StorageLocked_UnavailableAndNoRead()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);

        var section = await new ProposalsProjection(this.store, storage).RenderAsync(StateTestKit.Context(), 160, CancellationToken.None);

        Assert.Equal("unavailable (storage locked)", section!.Body);
        await this.store.DidNotReceive().CountPendingProposalsAsync(Arg.Any<CancellationToken>());
    }
}
