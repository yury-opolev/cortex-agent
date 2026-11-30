using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// With <c>Agent:Grounding:Replies</c> on: one line when this conversation's last labelled reply stated values that
/// were not found in evidence (grounding spec §6), e.g. <c>your last reply: 1 value not found in evidence ("92%")</c>.
/// History bytes are never changed; nothing is shown while storage is locked or every value was found.
/// </summary>
public sealed class ReplyGroundingProjection : IStateProjection
{
    private readonly IEventLog events;
    private readonly IOutboxStore messages;
    private readonly Func<GroundingOptions> grounding;
    private readonly IOptionsMonitor<StateSnapshotConfig> options;
    private readonly IStorageState? storage;

    /// <summary>Creates the projection; with <paramref name="storage"/> it never waits for a storage key.</summary>
    public ReplyGroundingProjection(IEventLog events, IOutboxStore messages, Func<GroundingOptions> grounding, IOptionsMonitor<StateSnapshotConfig> options, IStorageState? storage = null)
    {
        this.events = events;
        this.messages = messages;
        this.grounding = grounding;
        this.options = options;
        this.storage = storage;
    }

    /// <inheritdoc />
    public string Name => "reply_grounding";

    /// <inheritdoc />
    public int Order => 21;

    /// <inheritdoc />
    public int BudgetChars => 200;

    /// <inheritdoc />
    public async ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var settings = this.grounding();
        if (!settings.Enabled || !settings.Replies || context.ChannelId is not { } channel || this.storage is { CanServeWithoutWaiting: false })
        {
            return null;
        }

        var since = context.Now.AddHours(-this.options.CurrentValue.RecentHours);
        var last = await this.events.GetLastReplyGroundingAsync(channel, since, cancellationToken).ConfigureAwait(false);
        if (last is null || GroundingSpanCodec.Decode(last.Grounding) is not { Ungrounded: > 0 } result || last.MessageRowId is not { } rowId)
        {
            return null;
        }

        var text = await this.messages.GetOutboxPayloadTextAsync(rowId, cancellationToken).ConfigureAwait(false);
        if (GroundingRenderer.ReplyTailLine(GroundingRenderer.Resolve(result, text)) is not { } line)
        {
            return null;
        }

        return new StateSection(this.Name, line.Length > budgetChars ? line[..budgetChars] : line, 0);
    }
}
