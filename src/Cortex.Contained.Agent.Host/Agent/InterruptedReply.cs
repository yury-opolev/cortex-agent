using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// What history, the message store and the memory extraction buffer keep of a reply the user
/// interrupted: only what was heard.
/// </summary>
internal static class InterruptedReply
{
    /// <summary>Stands in for a reply of which nothing was heard (history entries must not be empty).</summary>
    public const string Unheard = "[nothing was heard: the user interrupted before any of this reply was played]";

    /// <summary>The user interrupted the conversation's reply after hearing <paramref name="playedText"/>.</summary>
    public static async Task RecordAsync(AgentSession session, string channelId, string playedText, IMessageStore store)
    {
        // Skipped while a composer run owns the turn — this session's trailing assistant message then belongs to
        // an earlier, finished turn, and rewriting it would destroy an unrelated reply.
        string? replaced = null;
        if (!session.ForeignTurnInFlight)
        {
            replaced = session.GetHistory() is [.., { Role: "assistant", ToolCalls: null or { Count: 0 } } tail] ? tail.Content : null;
            AgentRuntime.TruncateLastAssistantTurn(session, playedText);
        }

        // A turn still generating stores playedText when it persists its reply, or at its end.
        var generating = session.MarkInterrupted(playedText);
        var recordId = session.LastAssistantRecordId;
        if (recordId != 0)
        {
            // The turn was already persisted (late barge-in on a short reply).
            await store.UpdateContentAsync(recordId, playedText, CancellationToken.None).ConfigureAwait(false);
            session.ClearInterruption();
            if (replaced is not null)
            {
                session.ReplaceExtractedReply(replaced, playedText);
            }
        }
        else if (!generating && !session.ForeignTurnInFlight)
        {
            await PersistAsync(session, channelId, playedText, store).ConfigureAwait(false);
        }
    }

    /// <summary>Ends the generation; an interrupted turn that stored no reply (aborted, failed) stores what was heard.</summary>
    public static Task EndTurnAsync(AgentSession session, string channelId, IMessageStore store, bool isComposerRun)
        => session.EndGeneration() is { } heard && !isComposerRun
            ? PersistAsync(session, channelId, heard, store)
            : Task.CompletedTask;

    private static async Task PersistAsync(AgentSession session, string channelId, string playedText, IMessageStore store)
    {
        var recordId = await store.SaveMessageAsync(
            userId: "assistant",
            channelId: channelId,
            role: "assistant",
            content: playedText,
            timestamp: DateTimeOffset.UtcNow,
            messageId: Guid.NewGuid().ToString("N"),
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        session.SetLastAssistantRecordId(recordId);
        session.ClearInterruption();
        Buffer(session, playedText, recordId);
    }

    /// <summary>Adds the final reply to history; an interrupted turn keeps only what was heard.</summary>
    public static void AddFinalReply(AgentSession session, string responseText)
    {
        if (session.InterruptedPlayedText is { } heard)
        {
            session.ReplaceOrAppendTrailingAssistant(heard);
        }
        else
        {
            session.AddMessage(new LlmMessage { Role = "assistant", Content = responseText });
        }
    }

    private static void Buffer(AgentSession session, string playedText, long recordId)
    {
        var buffered = session.PeekAllExtractionEntries();
        if (buffered is [.., { Role: "assistant" } last] && last.Content == playedText)
        {
            return;
        }

        var asked = session.GetHistory().LastOrDefault(m => m.Role == "user" && m.MessageType == LlmMessageType.Normal);
        if (asked?.Content is { } words && buffered.LastOrDefault(e => e.Role == "user")?.Content != words)
        {
            session.AppendToExtractionBuffer(new ExtractionEntry { Role = "user", Content = words, Timestamp = asked.Timestamp });
        }

        session.AppendToExtractionBuffer(new ExtractionEntry
        {
            Role = "assistant",
            Content = playedText,
            Timestamp = DateTimeOffset.UtcNow,
            SourceRef = recordId > 0 ? Memory.MemorySources.Message(recordId) : null,
        });
    }
}
