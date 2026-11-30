using Cortex.Contained.Agent.Host.Tools;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// Where and how the conversation is happening. Always renders, so even an otherwise empty snapshot
/// carries its <c>as_of</c> time.
/// </summary>
public sealed class ClockProjection : IStateProjection
{
    /// <inheritdoc />
    public string Name => "clock";

    /// <inheritdoc />
    public int Order => 10;

    /// <inheritdoc />
    public int BudgetChars => 200;

    /// <inheritdoc />
    public ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var label = ChannelCatalog.ByCanonicalId(context.ChannelId)?.PromptLabel;
        var channel = context.ChannelId is null
            ? "none"
            : label is null ? context.ChannelId : $"{label} ({context.ChannelId})";
        var body = $"channel: {channel}\nvoice: {(context.IsVoice ? "yes" : "no")}";
        if (body.Length > budgetChars)
        {
            body = body[..budgetChars];
        }

        return ValueTask.FromResult<StateSection?>(new StateSection(this.Name, body, 0));
    }
}
