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
    public void Merge_OverCap_DropsEvidenceBeforeMessages()
    {
        var existing = new List<string> { "msg:1", "msg:2" };
        existing.AddRange(Enumerable.Range(1, 18).Select(i => $"ev_{i:D3}"));

        var merged = MemorySources.Merge(existing, ["ev_100", "msg:3"]);

        Assert.Equal(MemorySources.MaxSources, merged.Count);
        Assert.Contains("msg:1", merged);
        Assert.Contains("msg:2", merged);
        Assert.Equal("msg:3", merged[^1]);
        Assert.DoesNotContain("ev_001", merged);
        Assert.DoesNotContain("ev_002", merged);
        Assert.Contains("ev_100", merged);
    }

    [Fact]
    public void Merge_RepeatedWritesOverCap_NeverEvictMessageOrOwnerEditBeforeEvidence()
    {
        IReadOnlyList<string> stored = ["owner-edit:2026-11-01", "msg:7"];
        for (var round = 0; round < 12; round++)
        {
            stored = MemorySources.Merge(stored, [$"ev_{round:D3}a", $"ev_{round:D3}b", $"ev_{round:D3}c"]);
            Assert.Contains("owner-edit:2026-11-01", stored);
            Assert.Contains("msg:7", stored);
        }

        Assert.Equal(MemorySources.MaxSources, stored.Count);
        Assert.Equal("ev_011c", stored[^1]);
    }

    [Fact]
    public void CurrentTurn_ThenMergeThenRender_ShowsOwnerMessageAndNewestEvidenceOrder()
    {
        var run = new Host.Events.RunProvenance("run_x", Host.Events.AuthorKinds.Main, null, "ch", null) { UserMessageRowId = 42 };
        run.Evidence.Add("ev_old");
        run.Evidence.Add("ev_new");
        IReadOnlyList<string> turn;
        using (Host.Events.RunScope.Begin(run))
        {
            turn = MemorySources.CurrentTurn();
        }

        Assert.Equal(["ev_old", "ev_new", "msg:42"], turn);
        var stored = MemorySources.Merge(["owner-edit:2026-11-01"], turn);

        var line = MemorySourceRenderer.Render(stored, new Dictionary<long, MessageSourceInfo> { [42] = new(42, "user", "ch", new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero)) });

        Assert.Equal("Source: owner edit, 2026-11-01; user, ch, 2026-11-02 (msg:42) +2 more", line);
    }

    [Fact]
    public void Render_MoreReferencesThanShown_PrefersMessageThenNewestEvidence()
    {
        var line = MemorySourceRenderer.Render(["ev_old", "ev_new", "msg:5"], null);

        Assert.Equal("Source: msg:5; tool result (ev_new) +1 more", line);
    }

    [Fact]
    public void Render_InferredOutranksEvidence()
    {
        var line = MemorySourceRenderer.Render(["ev_a", "inferred:msg:9", "ev_b"], null);

        Assert.Equal("Source: inferred — msg:9; tool result (ev_b) +1 more", line);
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
