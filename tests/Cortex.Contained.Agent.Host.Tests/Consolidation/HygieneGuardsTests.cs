using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class HygieneGuardsTests
{
    private static readonly DateOnly Today = new(2026, 11, 30);
    private static readonly HashSet<string> NoneQuarantined = new(StringComparer.Ordinal);

    private static HygieneMemory Memory(string id, string content, int updatedDay, params string[] sources) =>
        new(id, content, ConsolidationTestKit.Local(1, 9), ConsolidationTestKit.Local(updatedDay, 9), sources);

    private static HygieneGuardResult Apply(IReadOnlyList<HygieneVerdict> verdicts, IReadOnlyList<HygieneMemory> memories, int remaining = 10, IReadOnlySet<string>? quarantined = null) =>
        HygieneGuards.Apply(verdicts, memories.ToDictionary(m => m.MemoryId, StringComparer.Ordinal), quarantined ?? NoneQuarantined, Today, ConsolidationTestKit.Paris, remaining);

    [Fact]
    public void Contradicted_ByANewerMemory_IsAllowed()
    {
        var old = Memory("old", "Lives in Lyon", 20, "msg:1");
        var current = Memory("new", "Moved to Paris", 29, "msg:2");

        var result = Apply([new("old", true, HygieneReasons.Contradicted, "new")], [old, current]);

        var allowed = Assert.Single(result.Allowed);
        Assert.Same(old, allowed.Victim);
        Assert.Same(current, allowed.Survivor);
        Assert.Empty(result.Blocked);
    }

    [Theory]
    [InlineData("new", 29, 20, HygieneGuardNames.SurvivorNotNewer)]
    [InlineData(null, 20, 29, HygieneGuardNames.NoSurvivor)]
    [InlineData("old", 20, 29, HygieneGuardNames.NoSurvivor)]
    [InlineData("missing", 20, 29, HygieneGuardNames.NoSurvivor)]
    public void Contradicted_WithoutANewerSurvivor_IsBlocked(string? by, int victimDay, int survivorDay, string guard)
    {
        var result = Apply([new("old", true, HygieneReasons.Superseded, by)], [Memory("old", "a", victimDay), Memory("new", "b", survivorDay)]);

        Assert.Empty(result.Allowed);
        Assert.Equal(new HygieneBlock("old", guard), Assert.Single(result.Blocked));
    }

    [Fact]
    public void OwnerEditedVictim_IsNeverInvalidated()
    {
        var result = Apply([new("old", true, HygieneReasons.Contradicted, "new")], [Memory("old", "a", 20, "owner-edit:2026-11-20"), Memory("new", "b", 29)]);

        Assert.Equal(HygieneGuardNames.OwnerEdit, Assert.Single(result.Blocked).Guard);
    }

    [Fact]
    public void OwnerEditedVictim_StillGuarded_AfterManyLaterSourcesWereMerged()
    {
        var sources = MemorySources.Merge(["owner-edit:2026-11-01"], Enumerable.Range(1, 25).Select(i => $"msg:{i}"));

        var result = Apply([new("old", true, HygieneReasons.Contradicted, "new")], [Memory("old", "a", 20, [.. sources]), Memory("new", "b", 29)]);

        Assert.Equal(MemorySources.MaxSources, sources.Count);
        Assert.Equal(HygieneGuardNames.OwnerEdit, Assert.Single(result.Blocked).Guard);
    }

    [Fact]
    public void QuarantinedVictim_IsNeverInvalidated()
    {
        var result = Apply([new("old", true, HygieneReasons.Contradicted, "new")], [Memory("old", "a", 20), Memory("new", "b", 29)], quarantined: new HashSet<string>(StringComparer.Ordinal) { "old" });

        Assert.Equal(HygieneGuardNames.Quarantined, Assert.Single(result.Blocked).Guard);
    }

    [Fact]
    public void Expired_WithAPastForwardDate_IsAllowed()
    {
        var result = Apply([new("dentist", true, HygieneReasons.Expired, null)], [Memory("dentist", "Dentist appointment on 2026-11-27", 20)]);

        Assert.Null(Assert.Single(result.Allowed).Survivor);
    }

    [Theory]
    [InlineData("Dentist appointment on 2026-12-02")]
    [InlineData("Prefers tea")]
    [InlineData("Moved to Paris on 2024-03-01")]
    public void Expired_WithoutAPastForwardDate_IsBlocked(string content)
    {
        var result = Apply([new("m", true, HygieneReasons.Expired, null)], [Memory("m", content, 20)]);

        Assert.Equal(HygieneGuardNames.NotExpired, Assert.Single(result.Blocked).Guard);
    }

    [Fact]
    public void UnknownReason_IsBlocked()
    {
        var result = Apply([new("m", true, "outdated", null)], [Memory("m", "x", 20)]);

        Assert.Equal(HygieneGuardNames.UnknownReason, Assert.Single(result.Blocked).Guard);
    }

    [Fact]
    public void SurvivorThatIsItselfInvalidated_DoesNotCount()
    {
        var result = Apply(
            [new("a", true, HygieneReasons.Superseded, "b"), new("b", true, HygieneReasons.Expired, null)],
            [Memory("a", "x", 20), Memory("b", "Trip on 2026-11-25", 21)]);

        Assert.Equal("b", Assert.Single(result.Allowed).Victim.MemoryId);
        Assert.Equal(new HygieneBlock("a", HygieneGuardNames.SurvivorInvalidated), Assert.Single(result.Blocked));
    }

    [Fact]
    public void NightlyCap_LimitsTheAllowedInvalidations()
    {
        var result = Apply(
            [new("a", true, HygieneReasons.Expired, null), new("b", true, HygieneReasons.Expired, null)],
            [Memory("a", "Call on 2026-11-25", 20), Memory("b", "Visit on 2026-11-26", 20)],
            remaining: 1);

        Assert.Equal("a", Assert.Single(result.Allowed).Victim.MemoryId);
        Assert.Equal(new HygieneBlock("b", HygieneGuardNames.NightlyCap), Assert.Single(result.Blocked));
    }

    [Fact]
    public void KeepVerdicts_AreIgnored()
    {
        var result = Apply([new("m", false, null, null)], [Memory("m", "x", 20)]);

        Assert.Empty(result.Allowed);
        Assert.Empty(result.Blocked);
    }
}
