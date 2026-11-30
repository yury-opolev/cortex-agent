namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Read side of <see cref="SubagentSessionStore"/> used by the state snapshot.</summary>
public interface ISubagentStateReader
{
    /// <summary>Queued, running or revising tasks, oldest first.</summary>
    IReadOnlyList<SubagentTask> GetActive();

    /// <summary>The most recently created tasks, newest first.</summary>
    IReadOnlyList<SubagentTask> GetRecent(int limit, bool includeTerminal);
}
