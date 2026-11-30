namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>The single outbound send path (spec Part A).</summary>
public interface IOutbox
{
    /// <summary>
    /// Stores and dispatches <paramref name="request"/> inline and returns its outcome. Never throws for
    /// transport failures (they become <see cref="OutboxState.Ambiguous"/> / <see cref="OutboxState.Failed"/>);
    /// <paramref name="cancellationToken"/> only applies before the row is written.
    /// </summary>
    Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken);
}
