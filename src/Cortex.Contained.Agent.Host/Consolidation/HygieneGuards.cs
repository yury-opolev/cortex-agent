namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>A deletion the guards allow.</summary>
/// <param name="Victim">The memory to delete.</param>
/// <param name="Reason">A <see cref="HygieneReasons"/> value.</param>
/// <param name="Survivor">The newer memory that receives the victim's sources (contradicted/superseded).</param>
public sealed record HygieneInvalidation(HygieneMemory Victim, string Reason, HygieneMemory? Survivor);

/// <summary>A judged invalidation the guards refused.</summary>
/// <param name="MemoryId">The memory the judge wanted to delete.</param>
/// <param name="Guard">A <see cref="HygieneGuardNames"/> value.</param>
public sealed record HygieneBlock(string MemoryId, string Guard);

/// <summary>Guards' output.</summary>
/// <param name="Allowed">Deletions to perform, in verdict order.</param>
/// <param name="Blocked">Refused verdicts.</param>
public sealed record HygieneGuardResult(IReadOnlyList<HygieneInvalidation> Allowed, IReadOnlyList<HygieneBlock> Blocked);

/// <summary>Names of the hygiene guards (metric tag <c>guard</c>, step counter <c>blocked_&lt;guard&gt;</c>).</summary>
public static class HygieneGuardNames
{
    /// <summary>The memory is quarantined (D10).</summary>
    public const string Quarantined = "quarantined";

    /// <summary>The owner created or edited the memory.</summary>
    public const string OwnerEdit = "owner_edit";

    /// <summary>The reason is not one of <see cref="HygieneReasons"/>.</summary>
    public const string UnknownReason = "unknown_reason";

    /// <summary>Contradicted/superseded without a valid other memory of the same batch.</summary>
    public const string NoSurvivor = "no_survivor";

    /// <summary>The survivor is not newer (<c>UpdatedAt</c>) than the victim.</summary>
    public const string SurvivorNotNewer = "survivor_not_newer";

    /// <summary>The survivor is itself being invalidated.</summary>
    public const string SurvivorInvalidated = "survivor_invalidated";

    /// <summary>Expired without a detected date before today.</summary>
    public const string NotExpired = "not_expired";

    /// <summary>Over <see cref="ConsolidationOptions.MaxInvalidationsPerNight"/>.</summary>
    public const string NightlyCap = "nightly_cap";
}

/// <summary>
/// Code-enforced hygiene guards (spec §2.6): never quarantined or owner-edited victims; contradicted/superseded only
/// with a newer survivor from the same batch; expired only when <see cref="TimeBoundDetector"/> finds a forward date
/// before today; at most <c>remaining</c> deletions.
/// </summary>
public static class HygieneGuards
{
    /// <summary>Splits <paramref name="verdicts"/> into allowed deletions and blocked verdicts.</summary>
    public static HygieneGuardResult Apply(
        IReadOnlyList<HygieneVerdict> verdicts,
        IReadOnlyDictionary<string, HygieneMemory> batch,
        IReadOnlySet<string> quarantined,
        DateOnly today,
        TimeZoneInfo zone,
        int remaining)
    {
        ArgumentNullException.ThrowIfNull(verdicts);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(quarantined);
        ArgumentNullException.ThrowIfNull(zone);

        var candidates = new List<HygieneInvalidation>();
        var blocked = new List<HygieneBlock>();
        foreach (var verdict in verdicts)
        {
            if (!verdict.Invalidate || !batch.TryGetValue(verdict.MemoryId, out var victim))
            {
                continue;
            }

            var guard = Check(verdict, victim, batch, quarantined, today, zone, out var survivor);
            if (guard is null)
            {
                candidates.Add(new HygieneInvalidation(victim, verdict.Reason!, survivor));
            }
            else
            {
                blocked.Add(new HygieneBlock(victim.MemoryId, guard));
            }
        }

        var victims = candidates.Select(c => c.Victim.MemoryId).ToHashSet(StringComparer.Ordinal);
        var allowed = new List<HygieneInvalidation>();
        foreach (var candidate in candidates)
        {
            if (candidate.Survivor is { } survivor && victims.Contains(survivor.MemoryId))
            {
                blocked.Add(new HygieneBlock(candidate.Victim.MemoryId, HygieneGuardNames.SurvivorInvalidated));
            }
            else if (allowed.Count >= Math.Max(0, remaining))
            {
                blocked.Add(new HygieneBlock(candidate.Victim.MemoryId, HygieneGuardNames.NightlyCap));
            }
            else
            {
                allowed.Add(candidate);
            }
        }

        return new HygieneGuardResult(allowed, blocked);
    }

    private static string? Check(
        HygieneVerdict verdict,
        HygieneMemory victim,
        IReadOnlyDictionary<string, HygieneMemory> batch,
        IReadOnlySet<string> quarantined,
        DateOnly today,
        TimeZoneInfo zone,
        out HygieneMemory? survivor)
    {
        survivor = null;
        if (quarantined.Contains(victim.MemoryId))
        {
            return HygieneGuardNames.Quarantined;
        }

        if (victim.OwnerEdited)
        {
            return HygieneGuardNames.OwnerEdit;
        }

        if (!HygieneReasons.IsKnown(verdict.Reason))
        {
            return HygieneGuardNames.UnknownReason;
        }

        if (string.Equals(verdict.Reason, HygieneReasons.Expired, StringComparison.Ordinal))
        {
            return TimeBoundDetector.Detect(victim.Content, victim.UpdatedLocalDate(zone)) is { } match && match.Date < today
                ? null
                : HygieneGuardNames.NotExpired;
        }

        if (verdict.ByMemoryId is not { } byId
            || string.Equals(byId, victim.MemoryId, StringComparison.Ordinal)
            || quarantined.Contains(byId)
            || !batch.TryGetValue(byId, out var newer))
        {
            return HygieneGuardNames.NoSurvivor;
        }

        if (newer.UpdatedAt <= victim.UpdatedAt)
        {
            return HygieneGuardNames.SurvivorNotNewer;
        }

        survivor = newer;
        return null;
    }
}
