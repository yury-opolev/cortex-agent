namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// Conversation/message history, channel summaries, and export/import methods
/// exposed by the agent. Part of the composed <see cref="IAgentHub"/> surface —
/// these methods share the single SignalR hub connection and route by method name.
/// </summary>
public interface IHistoryHub
{
    /// <summary>List conversations grouped by channel.</summary>
    Task<ConversationListResult> GetConversations(string? channelId, int limit, int offset);

    /// <summary>Get messages for a conversation/channel.</summary>
    Task<MessageListResult> GetMessages(string conversationId, int limit, int offset);

    /// <summary>Search messages across all conversations.</summary>
    Task<MessageListResult> SearchMessages(string query, int limit);

    /// <summary>Delete all messages for a conversation/channel. Returns count deleted.</summary>
    Task<int> DeleteConversation(string conversationId);

    /// <summary>Clear all messages across all channels. Returns count deleted.</summary>
    Task<int> ClearAllMessages();

    /// <summary>Delete messages older than the given timestamp across all channels. Returns count deleted.</summary>
    Task<int> DeleteMessagesOlderThan(DateTimeOffset olderThan);

    /// <summary>Delete messages older than the given timestamp for a specific channel. Returns count deleted.</summary>
    Task<int> DeleteChannelMessagesOlderThan(string channelId, DateTimeOffset olderThan);

    /// <summary>
    /// Delete history through the erasure workflow and report erasure status and how many
    /// curated memories were quarantined for review.
    /// </summary>
    Task<HistoryPurgeResultDto> PurgeHistory(HistoryPurgeRequestDto request);

    /// <summary>Show or hide the history recall tools at runtime (behaviour-gate arms). Returns the effective state.</summary>
    Task<bool> SetHistoryRecallTools(bool enabled);

    /// <summary>
    /// Run the explicit event backfill in a maintenance window: legacy_import events for messages
    /// stored before the event log existed. Idempotent; never resurrects purged rows.
    /// </summary>
    Task<EventBackfillResultDto> BackfillHistoryEvents();

    /// <summary>
    /// Start the memory source backfill as a background job on the agent: each memory without sources gets the
    /// history message it most likely came from, as an inferred source. Returns at once with the job's status;
    /// a job already running is not an error (its status is returned). Idempotent; logs counts only.
    /// </summary>
    Task<MemorySourceBackfillStatusDto> StartMemorySourceBackfill();

    /// <summary>State and live progress of the memory source backfill job (poll while running).</summary>
    Task<MemorySourceBackfillStatusDto> GetMemorySourceBackfillStatus();

    /// <summary>
    /// Where message <paramref name="messageId"/> sits in channel <paramref name="channelId"/>'s History view: the
    /// number of visible messages after it (newest first), or null when it is not a visible message of that channel.
    /// Used to open a memory's source in History.
    /// </summary>
    Task<long?> LocateHistoryMessage(string channelId, long messageId);

    /// <summary>
    /// List distinct channels that have at least one message, along with each channel's
    /// message count and last-activity timestamp. Ordered by most recent activity first.
    /// </summary>
    Task<IReadOnlyList<ChannelSummaryDto>> GetChannelSummaries();

    /// <summary>Export all agent data (memories, messages, tasks) as a single bundle.</summary>
    Task<ExportBundle> ExportAll();

    /// <summary>Export all memories.</summary>
    Task<ExportMemoriesPayload> ExportMemories();

    /// <summary>Export all messages.</summary>
    Task<ExportMessagesPayload> ExportMessages();

    /// <summary>Export all scheduled tasks.</summary>
    Task<ExportTasksPayload> ExportTasks();

    /// <summary>Import a full export bundle, replacing all existing data.</summary>
    Task<ImportResult> ImportAll(ExportBundle bundle);

    /// <summary>Import memories.</summary>
    Task<ImportResult> ImportMemories(ImportMemoriesRequest request);

    /// <summary>Import messages.</summary>
    Task<ImportResult> ImportMessages(ImportMessagesRequest request);

    /// <summary>Import scheduled tasks.</summary>
    Task<ImportResult> ImportTasks(ImportTasksRequest request);
}
