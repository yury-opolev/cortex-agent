using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class MemorySourcesTests
{
    [Fact]
    public void Merge_NewReferences_AppendedInOrder()
    {
        var merged = MemorySources.Merge(["msg:1"], ["msg:2", "msg:3"]);

        Assert.Equal(["msg:1", "msg:2", "msg:3"], merged);
    }

    [Fact]
    public void Merge_Duplicates_KeptOnceAtFirstPosition()
    {
        var merged = MemorySources.Merge(["msg:1", "msg:2"], ["msg:2", "msg:1", "msg:4"]);

        Assert.Equal(["msg:1", "msg:2", "msg:4"], merged);
    }

    [Fact]
    public void Merge_OverCap_DropsOldest()
    {
        var existing = Enumerable.Range(1, 19).Select(i => $"msg:{i}").ToList();

        var merged = MemorySources.Merge(existing, ["msg:100", "msg:101", "msg:102"]);

        Assert.Equal(MemorySources.MaxSources, merged.Count);
        Assert.Equal("msg:3", merged[0]);
        Assert.Equal("msg:102", merged[^1]);
    }

    [Fact]
    public void Merge_OwnerEditMarker_IsNeverDroppedByTheCap()
    {
        var existing = Enumerable.Range(0, 20).Select(i => i == 0 ? "owner-edit:2026-11-01" : $"msg:{i}").ToList();

        var merged = MemorySources.Merge(existing, ["msg:100", "msg:101"]);

        Assert.Equal(MemorySources.MaxSources, merged.Count);
        Assert.Equal("owner-edit:2026-11-01", merged[0]);
        Assert.Equal("msg:101", merged[^1]);
        Assert.DoesNotContain("msg:1", merged);
        Assert.DoesNotContain("msg:2", merged);
    }

    [Fact]
    public void Merge_NullsAndBlanks_Ignored()
    {
        Assert.Equal(["msg:1"], MemorySources.Merge(null, ["", "msg:1", " "]));
    }

    [Theory]
    [InlineData("msg:42", MemorySourceKind.Message, 42L, null)]
    [InlineData("inferred:msg:7", MemorySourceKind.InferredMessage, 7L, null)]
    [InlineData("owner-edit:2026-11-28", MemorySourceKind.OwnerEdit, null, "2026-11-28")]
    [InlineData("ev_abc123", MemorySourceKind.Event, null, null)]
    [InlineData("msg:not-a-number", MemorySourceKind.Unknown, null, null)]
    [InlineData("something-else", MemorySourceKind.Unknown, null, null)]
    public void Parse_KnownForms_Classified(string reference, MemorySourceKind kind, long? messageId, string? date)
    {
        var parsed = MemorySources.Parse(reference);

        Assert.Equal(kind, parsed.Kind);
        Assert.Equal(messageId, parsed.MessageId);
        Assert.Equal(date, parsed.Date);
        Assert.Equal(reference, parsed.Reference);
    }

    [Fact]
    public void RecordedMessageIds_IgnoresInferredOwnerEditsAndEvents()
    {
        var ids = MemorySources.RecordedMessageIds(["msg:1", "inferred:msg:2", "owner-edit:2026-01-01", "ev_x", "msg:3"]);

        Assert.Equal([1L, 3L], ids);
    }

    [Fact]
    public void Formatters_ProduceCanonicalReferences()
    {
        Assert.Equal("msg:18", MemorySources.Message(18));
        Assert.Equal("inferred:msg:18", MemorySources.Inferred(18));
        Assert.Equal("owner-edit:2026-11-28", MemorySources.OwnerEdit(new DateTimeOffset(2026, 11, 28, 23, 0, 0, TimeSpan.Zero)));
    }
}
