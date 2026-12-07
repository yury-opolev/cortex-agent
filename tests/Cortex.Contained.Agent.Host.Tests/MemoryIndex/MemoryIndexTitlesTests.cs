using Cortex.Contained.Agent.Host.MemoryIndex;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class MemoryIndexTitlesTests
{
    [Fact]
    public void For_Titled_ReturnsTheWholeTitle()
    {
        var title = "Gym programme " + new string('x', 500);

        Assert.Equal(title, MemoryIndexTitles.For("  " + title + " ", "content"));
    }

    [Fact]
    public void For_Untitled_UsesTheFirst80ContentCharacters()
    {
        Assert.Equal(new string('a', 80), MemoryIndexTitles.For(null, new string('a', 100)));
        Assert.Equal("The owner trains on Monday", MemoryIndexTitles.For("   ", " The owner trains on Monday "));
    }

    [Fact]
    public void For_SurrogatePairAtTheCut_IsNotSplit()
    {
        var content = new string('a', 79) + "\U0001F600" + "rest of the note";

        Assert.Equal(new string('a', 79), MemoryIndexTitles.For(null, content));
    }

    [Fact]
    public void Fingerprint_IgnoresListingOrder()
    {
        MemoryIndexTitle[] first = [new("m1", "Gym"), new("m2", "Coffee")];
        MemoryIndexTitle[] second = [new("m2", "Coffee"), new("m1", "Gym")];

        Assert.Equal(MemoryIndexTitles.Fingerprint(first), MemoryIndexTitles.Fingerprint(second));
    }

    [Fact]
    public void Fingerprint_ChangesWithATitleOrAnId()
    {
        var baseline = MemoryIndexTitles.Fingerprint([new MemoryIndexTitle("m1", "Gym")]);

        Assert.Equal(64, baseline.Length);
        Assert.NotEqual(baseline, MemoryIndexTitles.Fingerprint([new MemoryIndexTitle("m1", "Gym programme")]));
        Assert.NotEqual(baseline, MemoryIndexTitles.Fingerprint([new MemoryIndexTitle("m9", "Gym")]));
        Assert.NotEqual(baseline, MemoryIndexTitles.Fingerprint([]));
    }

    [Fact]
    public void Version_IsMarker_OnlyForClearMarkers()
    {
        Assert.True(new MemoryIndexVersion(2, string.Empty, null, 0, DateTimeOffset.UnixEpoch, MemoryIndexSources.Cleared).IsMarker);
        Assert.False(new MemoryIndexVersion(1, string.Empty, "fp", 0, DateTimeOffset.UnixEpoch, MemoryIndexSources.Nightly).IsMarker);
    }
}
