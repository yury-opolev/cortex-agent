using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

internal static class ReplayFixtures
{
    public static readonly DateTimeOffset T0 = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);

    public static ReplayMessage Owner(long id, string conversation, DateTimeOffset at, string text) =>
        new(id, conversation, ReplayCorpusReader.CanonicalChannel(conversation), "user", text, at, MessageCategory.Normal, null);

    public static ReplayMessage Emma(long id, string conversation, DateTimeOffset at, string text, string? toolCalls = null, MessageCategory category = MessageCategory.Normal) =>
        new(id, conversation, ReplayCorpusReader.CanonicalChannel(conversation), "assistant", text, at, category, toolCalls);

    public static MessageRecord Row(ReplayMessage message) => new()
    {
        Id = message.Id,
        UserId = message.Role == "user" ? "owner" : "assistant",
        ChannelId = message.ConversationId,
        Role = message.Role,
        Content = message.Content,
        Timestamp = message.Timestamp,
        Category = message.Category,
        ToolCalls = message.ToolCalls,
    };

    /// <summary>An <see cref="IMessageStore"/> over <paramref name="messages"/> with the real paging semantics (newest page first, returned oldest-first).</summary>
    public static IMessageStore Store(params ReplayMessage[] messages) => Store(messages.Select(Row).ToArray());

    public static IMessageStore Store(params MessageRecord[] rows)
    {
        var store = Substitute.For<IMessageStore>();
        store.GetMessagesAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTimeOffset?>(), Arg.Any<long?>(), Arg.Any<MessageVisibility>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var conversation = call.ArgAt<string>(0);
                var limit = call.ArgAt<int>(1);
                var before = call.ArgAt<DateTimeOffset?>(2);
                var beforeId = call.ArgAt<long?>(3);
                var after = call.ArgAt<DateTimeOffset?>(5);
                var page = rows
                    .Where(r => r.ChannelId == conversation)
                    .Where(r => beforeId is { } id ? r.Id < id : before is null || r.Timestamp < before)
                    .Where(r => after is null || r.Timestamp >= after)
                    .OrderByDescending(r => r.Id).Take(limit).OrderBy(r => r.Id).ToList();
                return Task.FromResult(page);
            });
        store.GetChannelSummariesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(rows
            .GroupBy(r => r.ChannelId)
            .Select(g => new ChannelSummary { ChannelId = g.Key, MessageCount = g.Count(), LastActivity = g.Max(r => r.Timestamp) })
            .ToList()));
        return store;
    }
}
