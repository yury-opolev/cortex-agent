using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Why the nightly job must not run right now (logged as the enum name).</summary>
public enum BusyReason
{
    /// <summary>Idle.</summary>
    None,

    /// <summary>The encrypted store is waiting for its key.</summary>
    StorageLocked,

    /// <summary>A message is being processed.</summary>
    TurnInFlight,

    /// <summary>Messages are queued.</summary>
    PendingMessages,

    /// <summary>A subagent is running.</summary>
    SubagentActive,

    /// <summary>A coding session had activity in the quiet period.</summary>
    CodingSessionActive,

    /// <summary>A voice conversation changed in the quiet period.</summary>
    VoiceActive,

    /// <summary>The owner wrote in the quiet period.</summary>
    RecentOwnerMessage,
}

/// <summary>The night job's view of the agent: busy = skip or pause, never interrupt the owner (spec §2.3).</summary>
public interface IAgentActivity
{
    /// <summary>The first busy reason, or <see cref="BusyReason.None"/>.</summary>
    ValueTask<BusyReason> CheckAsync(CancellationToken cancellationToken);

    /// <summary>Cancelled when a message arrives; capture it before a call and link it to the call's token.</summary>
    CancellationToken InterruptToken { get; }
}

/// <summary>
/// <see cref="IAgentActivity"/> over the runtime (<see cref="ITurnActivitySource"/>), the message store, subagents and
/// coding sessions. The quiet period is read per check so a settings change applies at once.
/// </summary>
public sealed class AgentActivity : IAgentActivity, IDisposable
{
    private readonly ITurnActivitySource turns;
    private readonly IOwnerMessageClock ownerMessages;
    private readonly Func<int> activeSubagents;
    private readonly Func<DateTimeOffset, bool> codingActiveSince;
    private readonly Func<int> quietMinutes;
    private readonly TimeProvider time;
    private readonly IStorageState? storage;
    private CancellationTokenSource interrupt = new();

    /// <summary>Creates the activity view and registers for message arrivals.</summary>
    public AgentActivity(
        ITurnActivitySource turns,
        IOwnerMessageClock ownerMessages,
        Func<int> activeSubagents,
        Func<DateTimeOffset, bool> codingActiveSince,
        Func<int> quietMinutes,
        TimeProvider time,
        IStorageState? storage = null)
    {
        ArgumentNullException.ThrowIfNull(turns);
        this.turns = turns;
        this.ownerMessages = ownerMessages;
        this.activeSubagents = activeSubagents;
        this.codingActiveSince = codingActiveSince;
        this.quietMinutes = quietMinutes;
        this.time = time;
        this.storage = storage;
        turns.SetMessageArrivedCallback(this.Interrupt);
    }

    /// <inheritdoc />
    public CancellationToken InterruptToken => Volatile.Read(ref this.interrupt).Token;

    /// <inheritdoc />
    public async ValueTask<BusyReason> CheckAsync(CancellationToken cancellationToken)
    {
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return BusyReason.StorageLocked;
        }

        if (this.turns.TurnsInFlight > 0)
        {
            return BusyReason.TurnInFlight;
        }

        if (this.turns.PendingMessages > 0)
        {
            return BusyReason.PendingMessages;
        }

        if (this.activeSubagents() > 0)
        {
            return BusyReason.SubagentActive;
        }

        var quietSince = this.time.GetUtcNow() - TimeSpan.FromMinutes(Math.Max(0, this.quietMinutes()));
        if (this.codingActiveSince(quietSince))
        {
            return BusyReason.CodingSessionActive;
        }

        if (this.turns.LastVoiceActivityAt is { } voice && voice > quietSince)
        {
            return BusyReason.VoiceActive;
        }

        var lastOwner = await this.ownerMessages.GetLastOwnerMessageAtAsync(cancellationToken).ConfigureAwait(false);
        return lastOwner is { } at && at > quietSince ? BusyReason.RecentOwnerMessage : BusyReason.None;
    }

    /// <inheritdoc />
    public void Dispose() => Volatile.Read(ref this.interrupt).Dispose();

    /// <summary>Cancels the current interrupt token and starts a fresh one (the old source is left to the GC).</summary>
    private void Interrupt()
    {
        var previous = Interlocked.Exchange(ref this.interrupt, new CancellationTokenSource());
        previous.Cancel();
    }
}
