using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class VerifyChunksTests
{
    /// <summary>A stored message on Paris wall time (November 2026).</summary>
    internal static MessageRecord Message(long id, string role, string content, int day, int hour, int minute = 0, MessageCategory category = MessageCategory.Normal) => new()
    {
        Id = id,
        UserId = role,
        ChannelId = "webchat-default",
        Role = role,
        Content = content,
        Timestamp = ConsolidationTestKit.Local(day, hour, minute),
        Category = category,
    };

    [Fact]
    public void Build_KeepsOnlyNormalUserMessagesAsOwnerMessages()
    {
        var chunks = VerifyChunks.Build(
            [
                Message(11, "user", "I train on Tuesdays now", 29, 9),
                Message(12, "assistant", "Noted.", 29, 9, 1),
                Message(13, "user", "Build finished", 29, 10, category: MessageCategory.External),
                Message(14, "user", "Thanks", 29, 11),
            ],
            ConsolidationTestKit.Paris);

        var chunk = Assert.Single(chunks);
        List<long> ownerIds = [.. chunk.OwnerMessages.Select(m => m.Id)];
        Assert.Equal([11L, 14L], ownerIds);
        Assert.Equal(["msg:11", "msg:12", "msg:13", "msg:14"], chunk.MessageRefs);
        Assert.Equal(ConsolidationTestKit.Local(29, 11), chunk.LastMessageAt);
        Assert.Contains("[msg:13 external", chunk.Transcript.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_LongDay_GivesEachChunkItsOwnMessages()
    {
        var text = new string('x', 1_400);
        List<MessageRecord> messages = [.. Enumerable.Range(1, 20).Select(i => Message(i, i % 2 == 0 ? "assistant" : "user", text, 29, 8, i))];

        var chunks = VerifyChunks.Build(messages, ConsolidationTestKit.Paris);

        Assert.True(chunks.Count > 1);
        Assert.Equal(messages.Select(m => MemorySources.Message(m.Id)), chunks.SelectMany(c => c.MessageRefs));
        Assert.All(chunks, c => Assert.All(c.OwnerMessages, m => Assert.Contains(MemorySources.Message(m.Id), c.MessageRefs)));
        Assert.Equal(ConsolidationTestKit.Local(29, 8, 20), chunks[^1].LastMessageAt);
    }

    [Fact]
    public void Build_NoMessages_IsEmpty() =>
        Assert.Empty(VerifyChunks.Build([], ConsolidationTestKit.Paris));
}
