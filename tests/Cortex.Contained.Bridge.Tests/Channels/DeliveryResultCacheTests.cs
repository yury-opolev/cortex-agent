using Cortex.Contained.Bridge.Channels;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Bridge.Tests.Channels;

public sealed class DeliveryResultCacheTests
{
    private readonly FakeTimeProvider time = new();

    [Fact]
    public void TryGet_WithinTtl_HitsAfterTtl_Misses()
    {
        var cache = new DeliveryResultCache(this.time, TimeSpan.FromMinutes(10));
        cache.Set("ob_1", new DeliveryOutcome(true, null, null));

        Assert.True(cache.TryGet("ob_1", out var hit));
        Assert.True(hit!.Ok);

        this.time.Advance(TimeSpan.FromMinutes(10));
        Assert.False(cache.TryGet("ob_1", out _));
    }

    [Fact]
    public void Set_OverCapacity_EvictsLeastRecentlyUsed()
    {
        var cache = new DeliveryResultCache(this.time, TimeSpan.FromMinutes(10), capacity: 2);
        cache.Set("a", new DeliveryOutcome(true, null, null));
        cache.Set("b", new DeliveryOutcome(false, DeliveryErrorKind.Rejected, null));
        Assert.True(cache.TryGet("a", out _));

        cache.Set("c", new DeliveryOutcome(true, null, null));

        Assert.True(cache.TryGet("a", out _));
        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("c", out _));
    }
}
