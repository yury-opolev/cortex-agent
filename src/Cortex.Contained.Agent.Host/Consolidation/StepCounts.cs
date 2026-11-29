namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Named counters of a step attempt (names are fixed identifiers, never content).</summary>
public sealed class StepCounts
{
    private readonly Dictionary<string, int> values = new(StringComparer.Ordinal);

    /// <summary>Adds <paramref name="amount"/> to <paramref name="name"/>.</summary>
    public void Add(string name, int amount = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        this.values[name] = this.Get(name) + amount;
    }

    /// <summary>The value of <paramref name="name"/> (0 when never added).</summary>
    public int Get(string name) => this.values.TryGetValue(name, out var value) ? value : 0;

    /// <summary>A copy of the counters.</summary>
    public IReadOnlyDictionary<string, int> Snapshot() => new Dictionary<string, int>(this.values, StringComparer.Ordinal);
}
