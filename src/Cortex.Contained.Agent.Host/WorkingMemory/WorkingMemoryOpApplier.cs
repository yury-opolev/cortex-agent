namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>Why an op was not applied (log and metric tag values).</summary>
public static class WorkingMemoryDropReasons
{
    /// <summary>The op names a thread that does not exist (or has faded).</summary>
    public const string UnknownId = "unknown_id";

    /// <summary>A required title or state is missing.</summary>
    public const string Invalid = "invalid";

    /// <summary>The title or state holds a secret-shaped token.</summary>
    public const string Secret = "secret";

    /// <summary>An update/add cites no ref that appears in the input.</summary>
    public const string NoRefs = "no_refs";

    /// <summary>An add cites no owner message (assistant, tool and external text alone cannot start a thread).</summary>
    public const string NoOwnerRef = "no_owner_ref";

    /// <summary>An entry with an unknown <c>op</c>.</summary>
    public const string UnknownOp = "unknown_op";
}

/// <summary>The threads after applying an edit.</summary>
/// <param name="Threads">New threads, most relevant first.</param>
/// <param name="Applied">Ops applied.</param>
/// <param name="Dropped">Ops dropped, by <see cref="WorkingMemoryDropReasons"/>.</param>
/// <param name="Expired">Threads removed because they were past the TTL.</param>
public sealed record WorkingMemoryApplyResult(IReadOnlyList<WorkingMemoryThread> Threads, int Applied, IReadOnlyDictionary<string, int> Dropped, int Expired);

/// <summary>
/// Applies reflector ops in code: refs must be ids from the input, secret-shaped text and ops on unknown ids are dropped,
/// titles and states are never truncated, <c>channels</c>/<c>startedAt</c>/<c>touchedAt</c> come from the cited exchanges,
/// threads not mentioned stay the same instances (byte-identical), expired threads are removed first.
/// </summary>
public static class WorkingMemoryOpApplier
{
    /// <summary>Refs kept per thread.</summary>
    public const int MaxRefsPerThread = 3;

    /// <summary>The threads touched within <paramref name="ttlHours"/>.</summary>
    public static IReadOnlyList<WorkingMemoryThread> Fade(IReadOnlyList<WorkingMemoryThread> threads, DateTimeOffset now, int ttlHours)
    {
        ArgumentNullException.ThrowIfNull(threads);
        var cutoff = now.AddHours(-ttlHours);
        return [.. threads.Where(t => t.TouchedAt >= cutoff)];
    }

    /// <summary>Applies <paramref name="edit"/> to <paramref name="previous"/> using <paramref name="exchanges"/> as the citable input.</summary>
    public static WorkingMemoryApplyResult Apply(
        IReadOnlyList<WorkingMemoryThread> previous,
        WorkingMemoryEdit edit,
        IReadOnlyList<WorkingMemoryExchange> exchanges,
        DateTimeOffset now,
        int ttlHours,
        Func<IReadOnlySet<string>, string>? newId = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(exchanges);

        var faded = Fade(previous, now, ttlHours);
        var threads = faded.ToList();
        var known = new Dictionary<string, WorkingMemoryExchange>(StringComparer.Ordinal);
        foreach (var exchange in exchanges)
        {
            known.TryAdd(exchange.Ref, exchange);
        }

        var dropped = new Dictionary<string, int>(StringComparer.Ordinal);
        if (edit.UnknownOps > 0)
        {
            dropped[WorkingMemoryDropReasons.UnknownOp] = edit.UnknownOps;
        }

        var applied = 0;
        var touched = new List<string>();
        foreach (var op in edit.Ops)
        {
            var reason = ApplyOne(threads, op, known, newId ?? WorkingMemoryIds.New, touched);
            if (reason is null)
            {
                applied++;
            }
            else
            {
                dropped[reason] = dropped.GetValueOrDefault(reason) + 1;
            }
        }

        threads = Rank(threads, edit.Order, touched);

        return new WorkingMemoryApplyResult(threads, applied, dropped, previous.Count - faded.Count);
    }

    private static string? ApplyOne(
        List<WorkingMemoryThread> threads,
        WorkingMemoryOp op,
        Dictionary<string, WorkingMemoryExchange> known,
        Func<IReadOnlySet<string>, string> newId,
        List<string> touched)
    {
        if (op.Kind == WorkingMemoryOpKind.Add)
        {
            if (string.IsNullOrWhiteSpace(op.Title) || string.IsNullOrWhiteSpace(op.State))
            {
                return WorkingMemoryDropReasons.Invalid;
            }

            if (WorkingMemorySecretCheck.HasSecret(op.Title) || WorkingMemorySecretCheck.HasSecret(op.State))
            {
                return WorkingMemoryDropReasons.Secret;
            }

            var cited = Cited(op.Refs, known);
            if (cited.Count == 0)
            {
                return WorkingMemoryDropReasons.NoRefs;
            }

            var ownerCited = OwnerOnly(cited);
            if (ownerCited.Count == 0)
            {
                return WorkingMemoryDropReasons.NoOwnerRef;
            }

            var id = newId(threads.Select(t => t.Id).ToHashSet(StringComparer.Ordinal));
            threads.Add(new WorkingMemoryThread
            {
                Id = id,
                Title = op.Title.Trim(),
                State = op.State.Trim(),
                Channels = ChannelsOf(cited),
                StartedAt = cited.Min(e => e.At),
                TouchedAt = ownerCited.Max(e => e.At),
                Refs = [.. cited.Select(e => e.Ref).Take(MaxRefsPerThread)],
                OwnerRefs = [.. ownerCited.Select(e => e.Ref).Take(MaxRefsPerThread)],
            });
            touched.Add(id);
            return null;
        }

        var index = threads.FindIndex(t => string.Equals(t.Id, op.Id, StringComparison.Ordinal));
        if (index < 0)
        {
            return WorkingMemoryDropReasons.UnknownId;
        }

        switch (op.Kind)
        {
            case WorkingMemoryOpKind.Drop:
                threads.RemoveAt(index);
                return null;

            case WorkingMemoryOpKind.Retitle:
                if (string.IsNullOrWhiteSpace(op.Title))
                {
                    return WorkingMemoryDropReasons.Invalid;
                }

                if (WorkingMemorySecretCheck.HasSecret(op.Title))
                {
                    return WorkingMemoryDropReasons.Secret;
                }

                threads[index] = threads[index] with { Title = op.Title.Trim() };
                return null;

            default:
                if (string.IsNullOrWhiteSpace(op.State))
                {
                    return WorkingMemoryDropReasons.Invalid;
                }

                if (WorkingMemorySecretCheck.HasSecret(op.State))
                {
                    return WorkingMemoryDropReasons.Secret;
                }

                var refs = Cited(op.Refs, known);
                if (refs.Count == 0)
                {
                    return WorkingMemoryDropReasons.NoRefs;
                }

                var current = threads[index];
                // Only the owner's own messages extend a thread's life; other citations change the state but not TouchedAt.
                var ownerRefs = OwnerOnly(refs);
                var newestOwner = ownerRefs.Count > 0 ? ownerRefs.Max(e => e.At) : (DateTimeOffset?)null;
                threads[index] = current with
                {
                    State = op.State.Trim(),
                    Channels = ChannelsOf(refs),
                    TouchedAt = newestOwner is { } owner && owner > current.TouchedAt ? owner : current.TouchedAt,
                    Refs = [.. refs.Select(e => e.Ref).Concat(current.Refs).Distinct(StringComparer.Ordinal).Take(MaxRefsPerThread)],
                    OwnerRefs = [.. ownerRefs.Select(e => e.Ref).Concat(current.OwnerRefs).Distinct(StringComparer.Ordinal).Take(MaxRefsPerThread)],
                };
                touched.Add(current.Id);
                return null;
        }
    }

    private static List<WorkingMemoryExchange> Cited(IReadOnlyList<string> refs, Dictionary<string, WorkingMemoryExchange> known) =>
        [.. refs.Distinct(StringComparer.Ordinal).Where(known.ContainsKey).Select(r => known[r])];

    private static List<WorkingMemoryExchange> OwnerOnly(List<WorkingMemoryExchange> cited) =>
        [.. cited.Where(e => e.Kind == WorkingMemoryExchangeKind.Owner)];

    private static List<string> ChannelsOf(List<WorkingMemoryExchange> cited) =>
        [.. cited.OrderBy(e => e.At).Select(e => e.ChannelId).Distinct(StringComparer.Ordinal)];

    // The renderer shows the first MaxThreads, so the order decides what the owner and Emma see: the reflector's explicit
    // order first, then threads this reflection added or updated (op order), then the rest, most recently touched first.
    private static List<WorkingMemoryThread> Rank(List<WorkingMemoryThread> threads, IReadOnlyList<string>? order, List<string> touched)
    {
        var byId = threads.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var ranked = new List<WorkingMemoryThread>(threads.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in (order ?? []).Concat(touched))
        {
            if (byId.TryGetValue(id, out var thread) && seen.Add(id))
            {
                ranked.Add(thread);
            }
        }

        ranked.AddRange(threads.Where(t => !seen.Contains(t.Id)).OrderByDescending(t => t.TouchedAt));
        return ranked;
    }
}
