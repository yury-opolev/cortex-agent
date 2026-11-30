using System.Globalization;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// One line when nightly rule-change proposals wait for the owner (spec §6), so the agent can mention them — and knows it
/// cannot apply them. Nothing while none wait; "unavailable" while storage is locked (like the notifications line).
/// </summary>
public sealed class ProposalsProjection : IStateProjection
{
    private readonly IRuleProposalStore store;
    private readonly IStorageState? storage;

    /// <summary>Creates the projection; with <paramref name="storage"/> it never waits for a storage key.</summary>
    public ProposalsProjection(IRuleProposalStore store, IStorageState? storage = null)
    {
        this.store = store;
        this.storage = storage;
    }

    /// <inheritdoc />
    public string Name => "proposals";

    /// <inheritdoc />
    public int Order => 27;

    /// <inheritdoc />
    public int BudgetChars => 160;

    /// <inheritdoc />
    public async ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return new StateSection(this.Name, "unavailable (storage locked)", 0);
        }

        var pending = await this.store.CountPendingProposalsAsync(cancellationToken).ConfigureAwait(false);
        if (pending <= 0)
        {
            return null;
        }

        var noun = pending == 1 ? "rule change" : "rule changes";
        var body = string.Create(CultureInfo.InvariantCulture, $"{pending} {noun} waiting for owner approval (Bridge → Settings); you cannot apply them");
        return new StateSection(this.Name, body.Length > budgetChars ? body[..budgetChars] : body, 0);
    }
}
