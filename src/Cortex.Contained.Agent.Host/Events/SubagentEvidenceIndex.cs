namespace Cortex.Contained.Agent.Host.Events;

/// <summary>
/// In-memory evidence ids per subagent task, so the follow-up turn that processes the subagent's completion can cite
/// what the subagent found. Bounded (oldest tasks dropped first); a restart forgets it.
/// </summary>
public sealed class SubagentEvidenceIndex
{
    /// <summary>Most evidence ids a follow-up inherits.</summary>
    public const int MaxInherited = 5;

    internal const int MaxTasks = 256;

    private readonly Lock gate = new();
    private readonly Dictionary<string, RunEvidence> tasks = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    /// <summary>Records evidence <paramref name="evidenceId"/> of subagent task <paramref name="taskId"/>.</summary>
    public void Add(string taskId, string evidenceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        lock (this.gate)
        {
            if (!this.tasks.TryGetValue(taskId, out var evidence))
            {
                evidence = new RunEvidence();
                this.tasks[taskId] = evidence;
                this.order.Enqueue(taskId);
                while (this.order.Count > MaxTasks)
                {
                    this.tasks.Remove(this.order.Dequeue());
                }
            }

            evidence.Add(evidenceId);
        }
    }

    /// <summary>Lets <paramref name="run"/>, a follow-up on a subagent, cite that subagent's evidence after its own.</summary>
    public void Inherit(RunProvenance run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.SourceSubagentId is { } taskId)
        {
            this.Inherit(run, taskId);
        }
    }

    /// <summary>Lets <paramref name="run"/> also cite subagent <paramref name="taskId"/>'s evidence (e.g. a completion consumed mid-turn), after what it already cites.</summary>
    public void Inherit(RunProvenance run, string taskId)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        RunEvidence? evidence;
        lock (this.gate)
        {
            this.tasks.TryGetValue(taskId, out evidence);
        }

        if (evidence is not null)
        {
            run.Evidence.Inherit(evidence.Own(MaxInherited));
        }
    }
}
