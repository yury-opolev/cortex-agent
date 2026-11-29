using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyDigestComposerTests
{
    private static readonly NotifyDigestLimits Limits = new(ItemChars: 400, MaxChars: 3000);

    private static QueuedNotification Item(string id, DateTimeOffset at, string label, string text, params string[] files) =>
        new(id, at, label, text, files.Length == 0 ? null : files.Select(f => new MediaAttachment { MimeType = "image/png", FileName = f }).ToList());

    [Fact]
    public void Compose_TwoItems_OrderedLinesHeaderAndFooter()
    {
        var items = new[]
        {
            Item("nq_b", NotifyTestKit.Winter(6, 50, day: 30), "subagent s9", "Gate changed\n to B12."),
            Item("nq_a", NotifyTestKit.Winter(22, 14), "scheduled task t1 (\"weather\")", "Rain from 07:00, 6°C."),
        };

        var digest = NotifyDigestComposer.Compose(items, Limits, NotifyTestKit.Paris);

        Assert.Equal(
            "While you were away — 2 updates (queued 22:14–06:50):\n"
            + "• 22:14 · scheduled task t1 (\"weather\") — Rain from 07:00, 6°C.\n"
            + "• 06:50 · subagent s9 — Gate changed to B12.\n"
            + "(full text: ask me, or history_search)",
            digest.Text);
        Assert.Equal(["nq_a", "nq_b"], digest.IncludedIds);
        Assert.Equal(0, digest.Omitted);
    }

    [Fact]
    public void Compose_OneItem_SingularHeaderWithoutRange()
    {
        var digest = NotifyDigestComposer.Compose([Item("nq_a", NotifyTestKit.Winter(22, 14), "timer", "Stretch.")], Limits, NotifyTestKit.Paris);

        Assert.StartsWith("While you were away — 1 update (queued 22:14):\n", digest.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Compose_LongItem_TruncatedToItemChars()
    {
        var digest = NotifyDigestComposer.Compose(
            [Item("nq_a", NotifyTestKit.Winter(22, 14), "timer", "abcdefghijklmnop")],
            new NotifyDigestLimits(ItemChars: 10, MaxChars: 3000),
            NotifyTestKit.Paris);

        Assert.Contains("— abcdefghi…\n", digest.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Compose_OverTotal_StopsWithMoreLineAndStaysWithinMax()
    {
        var items = Enumerable.Range(0, 6)
            .Select(i => Item($"nq_{i}", NotifyTestKit.Winter(22, 10 + i), "timer", new string('x', 60)))
            .ToList();

        var digest = NotifyDigestComposer.Compose(items, new NotifyDigestLimits(ItemChars: 400, MaxChars: 300), NotifyTestKit.Paris);

        Assert.True(digest.Text.Length <= 300, digest.Text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(digest.Omitted > 0);
        Assert.Contains($"(+{digest.Omitted} more — ask me)", digest.Text, StringComparison.Ordinal);
        Assert.StartsWith("While you were away — 6 updates", digest.Text, StringComparison.Ordinal);
        Assert.Equal(6, digest.IncludedIds.Count);
    }

    [Fact]
    public void Compose_Attachments_NewestFirstCappedAtFour()
    {
        var items = new[]
        {
            Item("nq_a", NotifyTestKit.Winter(22, 0), "t", "a", "a1", "a2"),
            Item("nq_b", NotifyTestKit.Winter(22, 10), "t", "b", "b1", "b2"),
            Item("nq_c", NotifyTestKit.Winter(22, 20), "t", "c", "c1", "c2"),
        };

        var digest = NotifyDigestComposer.Compose(items, Limits, NotifyTestKit.Paris);

        Assert.Equal(["c1", "c2", "b1", "b2"], digest.Attachments.Select(a => a.FileName!));
    }

    [Fact]
    public void Compose_NoItems_Throws()
    {
        Assert.Throws<ArgumentException>(() => NotifyDigestComposer.Compose([], Limits, NotifyTestKit.Paris));
    }

    [Fact]
    public void Compose_LabelledItems_SpansRebasedOntoTheDigestAndCutSpansDropped()
    {
        const string first = "Rain from\n 07:00, 6°C.";
        const string second = "Slept 7h47m, score 92%";
        var items = new[]
        {
            Item("nq_a", NotifyTestKit.Winter(22, 14), "weather", first) with { Grounding = Labelled(first, "ev_w") },
            Item("nq_b", NotifyTestKit.Winter(22, 20), "sleep", second) with { Grounding = Labelled(second, "ev_s") },
        };

        var digest = NotifyDigestComposer.Compose(items, new NotifyDigestLimits(ItemChars: 16, MaxChars: 3000), NotifyTestKit.Paris);

        var grounding = digest.Grounding!;
        Assert.Equal(["07:00", "7h47m"], grounding.Spans.Select(s => digest.Text.Substring(s.Start, s.Length)));
        Assert.Equal(GroundingResult.ShaOf(digest.Text), grounding.TextSha);
        Assert.Equal(2, grounding.Omitted);
    }

    [Fact]
    public void Compose_UnlabelledItems_HaveNoGrounding()
    {
        Assert.Null(NotifyDigestComposer.Compose([Item("nq_a", NotifyTestKit.Winter(22, 14), "timer", "Stretch.")], Limits, NotifyTestKit.Paris).Grounding);
    }

    private static GroundingResult Labelled(string text, string evidenceId)
    {
        var context = new ExtractionContext(NotifyTestKit.Paris, NotifyTestKit.Winter(22));
        var values = ValueExtractor.Extract(text, context).Values;
        return GroundingMatcher.Match(text, values, [], [new EvidenceItem(evidenceId, [.. values.Select(EvidenceValue.From)])], 40, partial: false);
    }
}
