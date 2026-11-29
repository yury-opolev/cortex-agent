using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class ExtractionSourceLabelsTests
{
    private static readonly IReadOnlyList<ExtractionEntry> Batch =
    [
        Entry("user", "I adopted an invented cat called Pixel.", "msg:11"),
        Entry("assistant", "Pixel is a lovely name.", "msg:12"),
        Entry("user", "She is three years old.", "msg:13"),
        Entry("assistant", "Noted.", null),
    ];

    [Fact]
    public void BuildConversation_Batch_LabelsMessagesWithoutIds()
    {
        var text = ExtractionSourceLabels.BuildConversation(Batch);

        Assert.Contains("[m1] User: I adopted an invented cat called Pixel.", text, StringComparison.Ordinal);
        Assert.Contains("[m2] Assistant: Pixel is a lovely name.", text, StringComparison.Ordinal);
        Assert.Contains("[m4] Assistant: Noted.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("msg:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_KnownLabels_MapToMessageReferences()
    {
        Assert.Equal(["msg:11", "msg:13"], ExtractionSourceLabels.Resolve(["m1", "[m3]"], Batch));
    }

    [Fact]
    public void Resolve_SomeUnknownLabels_KeepsTheKnownOnes()
    {
        Assert.Equal(["msg:12"], ExtractionSourceLabels.Resolve(["m2", "m9", "x"], Batch));
    }

    [Fact]
    public void Resolve_MissingLabels_FallsBackToStoredUserMessages()
    {
        Assert.Equal(["msg:11", "msg:13"], ExtractionSourceLabels.Resolve(null, Batch));
    }

    [Fact]
    public void Resolve_OnlyUnknownOrUnstoredLabels_FallsBackToStoredUserMessages()
    {
        Assert.Equal(["msg:11", "msg:13"], ExtractionSourceLabels.Resolve(["m4", "m0", "m99"], Batch));
    }

    private static ExtractionEntry Entry(string role, string content, string? sourceRef) =>
        new() { Role = role, Content = content, Timestamp = DateTimeOffset.UnixEpoch, SourceRef = sourceRef };
}
