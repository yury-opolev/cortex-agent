namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>When the owner last wrote (a stored <c>user</c> row of category Normal); implemented by <c>MessageStore</c>.</summary>
public interface IOwnerMessageClock
{
    /// <summary>The newest owner message time, or null when there is none.</summary>
    Task<DateTimeOffset?> GetLastOwnerMessageAtAsync(CancellationToken cancellationToken);
}
