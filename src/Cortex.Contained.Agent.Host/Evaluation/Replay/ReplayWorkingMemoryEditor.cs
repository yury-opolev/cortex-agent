using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>One edit operation as the reflector returns it (<c>update</c>, <c>add</c>, <c>drop</c>, <c>retitle</c>).</summary>
public sealed record ReplayWorkingMemoryOp(string? Op, string? Id, string? Title, string? State, IReadOnlyList<string>? Refs);

/// <summary>The reflector's whole answer: edit operations and an optional relevance order of thread ids.</summary>
public sealed record ReplayWorkingMemoryOps(IReadOnlyList<ReplayWorkingMemoryOp>? Ops, IReadOnlyList<string>? Order);

/// <summary>
/// Validates and applies edit operations exactly as the working-memory spec (A3.4) prescribes: refs only from the
/// input (at most 3), secret-shaped text dropped (<see cref="WorkingMemorySecretCheck"/>, the narrow rule), ops on unknown ids dropped,
/// no truncation, threads not mentioned kept byte-identical; channels and times set by code from the refs' messages;
/// threads past the TTL removed; output over the runaway guard keeps the previous version.
/// </summary>
public static class ReplayWorkingMemoryEditor
{
    public const int MaxRefs = 3;

    public static ReplayWorkingMemoryState Apply(
        ReplayWorkingMemoryState previous,
        ReplayWorkingMemoryOps answer,
        IReadOnlyList<ReplayExchange> exchanges,
        DateTimeOffset now,
        ReplayWorkingMemoryProfile profile,
        Func<string> newId)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(exchanges);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(newId);
        var messages = exchanges.SelectMany(e => e.Messages).GroupBy(m => m.Ref, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var threads = previous.Threads.Where(t => t.TouchedAt >= now - TimeSpan.FromHours(profile.ThreadTtlHours)).ToList();
        foreach (var op in answer.Ops ?? [])
        {
            var refs = (op.Refs ?? []).Where(messages.ContainsKey).Distinct(StringComparer.Ordinal).Take(MaxRefs).ToList();
            var index = op.Id is null ? -1 : threads.FindIndex(t => string.Equals(t.Id, op.Id, StringComparison.Ordinal));
            switch (op.Op)
            {
                case "update" when index >= 0 && refs.Count > 0 && Usable(op.State):
                    threads[index] = Touch(threads[index] with { State = op.State!.Trim() }, refs, messages);
                    break;
                case "add" when refs.Any(r => messages[r].IsOwner) && Usable(op.Title) && Usable(op.State):
                    {
                        var started = refs.Min(r => messages[r].Timestamp);
                        var created = new ReplayWorkingMemoryThread(newId(), op.Title!.Trim(), op.State!.Trim(), [], started, DateTimeOffset.MinValue, []);
                        threads.Add(Touch(created, refs, messages));
                        break;
                    }

                case "drop" when index >= 0:
                    threads.RemoveAt(index);
                    break;
                case "retitle" when index >= 0 && Usable(op.Title):
                    threads[index] = threads[index] with { Title = op.Title!.Trim() };
                    break;
                default:
                    break;
            }
        }

        if (answer.Order is { Count: > 0 } order)
        {
            var rank = order.Select((id, i) => (id, i)).GroupBy(x => x.id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
            threads = [.. threads.Select((t, i) => (t, i)).OrderBy(x => rank.TryGetValue(x.t.Id, out var r) ? r : int.MaxValue).ThenBy(x => x.i).Select(x => x.t)];
        }

        var next = new ReplayWorkingMemoryState(previous.Version + 1, now, threads);
        return Size(next) > profile.RunawayChars ? previous with { LastFailure = "runaway" } : next;
    }

    internal static int Size(ReplayWorkingMemoryState state) => state.Threads.Sum(t => t.Title.Length + t.State.Length);

    private static bool Usable(string? text) => !string.IsNullOrWhiteSpace(text) && !WorkingMemorySecretCheck.HasSecret(text);

    // Like the shipped applier: only the owner's own messages extend a thread's life (TouchedAt) and back it (OwnerRefs).
    private static ReplayWorkingMemoryThread Touch(ReplayWorkingMemoryThread thread, List<string> refs, Dictionary<string, ReplayMessage> messages)
    {
        var owner = refs.Where(r => messages[r].IsOwner).ToList();
        var newestOwner = owner.Count > 0 ? owner.Max(r => messages[r].Timestamp) : (DateTimeOffset?)null;
        return thread with
        {
            Refs = [.. refs.Concat(thread.Refs).Distinct(StringComparer.Ordinal).Take(MaxRefs)],
            OwnerRefs = [.. owner.Concat(thread.OwnerRefs).Distinct(StringComparer.Ordinal).Take(MaxRefs)],
            Channels = [.. refs.OrderBy(r => messages[r].Timestamp).Select(r => messages[r].ChannelId).Distinct(StringComparer.Ordinal)],
            TouchedAt = newestOwner is { } at && at > thread.TouchedAt ? at : thread.TouchedAt,
        };
    }
}
