using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Owns the ordered list of <see cref="LlmMessage"/> objects for a single conversation,
/// plus the <see cref="LastMessageAt"/> timestamp. All mutations are serialised through
/// an internal <see cref="Lock"/>.
/// </summary>
internal sealed class ConversationHistory
{
    private readonly List<LlmMessage> messages = [];
    private readonly Lock syncLock = new();
    private long epoch;

    /// <summary>
    /// Initialises the history; <see cref="LastMessageAt"/> is set to <see cref="DateTimeOffset.UtcNow"/>.
    /// </summary>
    public ConversationHistory()
    {
        this.LastMessageAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// UTC time content was last ADDED to the conversation: a message, reply, proactive delivery or barge-in
    /// text replacement. Removals and maintenance (prefix eviction by compaction, reference removal, trim,
    /// digest migration, <see cref="Rewrite"/>) never move it, so it reads as "last conversational activity".
    /// <see cref="Clear"/> does update it: a reset is an owner action.
    /// </summary>
    public DateTimeOffset LastMessageAt { get; internal set; }

    /// <summary>Number of messages currently in history.</summary>
    public int Count
    {
        get
        {
            lock (this.syncLock)
            {
                return this.messages.Count;
            }
        }
    }

    /// <summary>Add a message to the conversation history.</summary>
    public void Add(LlmMessage message)
    {
        lock (this.syncLock)
        {
            this.messages.Add(message);
            this.LastMessageAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Appends a group of messages as one atomic unit, never gluing onto the preceding turn.
    /// <para>
    /// Used for the tool-call trace that records a proactive delivery. Gluing is exactly what must
    /// not happen here: merging a fired timer's cue onto the assistant turn that started the timer
    /// produces a single message reading "…ninety seconds resting. / Rest is up." — an in-context
    /// example the model then reproduces in ONE turn, announcing the rest is over the moment it
    /// begins.
    /// </para>
    /// </summary>
    public void AddGroup(IReadOnlyList<LlmMessage> group)
    {
        if (group.Count == 0)
        {
            return;
        }

        lock (this.syncLock)
        {
            this.messages.AddRange(group);
            this.LastMessageAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Appends an assistant message to history. If the last message is already a
    /// plain assistant message (no tool calls), glues the new content onto it with a
    /// blank-line separator instead of adding a second consecutive assistant message.
    /// </summary>
    public void AppendOrGlueAssistant(string content)
    {
        lock (this.syncLock)
        {
            if (this.IsTrailingPlainAssistant())
            {
                var existing = this.messages[^1];
                var merged = existing.Content + "\n\n" + content;
                this.messages[^1] = existing with { Content = merged };
            }
            else
            {
                this.messages.Add(new LlmMessage
                {
                    Role = "assistant",
                    Content = content,
                    MessageType = LlmMessageType.Proactive,
                });
            }

            this.LastMessageAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Replaces the trailing plain assistant message's content (barge-in truncation),
    /// or appends a new assistant message if the last message is not a plain assistant turn.
    /// </summary>
    public void ReplaceOrAppendTrailingAssistant(string content)
    {
        lock (this.syncLock)
        {
            if (this.IsTrailingPlainAssistant())
            {
                this.messages[^1] = this.messages[^1] with { Content = content };
            }
            else
            {
                this.messages.Add(new LlmMessage
                {
                    Role = "assistant",
                    Content = content,
                    MessageType = LlmMessageType.Proactive,
                });
            }

            this.LastMessageAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Whether the last message is a plain assistant turn (no tool calls) — the shape that
    /// barge-in truncation and proactive-glue both append onto. Caller must hold the lock.
    /// </summary>
    private bool IsTrailingPlainAssistant() =>
        this.messages.Count > 0
        && this.messages[^1].Role == "assistant"
        && this.messages[^1].ToolCalls is null;

    /// <summary>Returns a snapshot of the full history as a new list.</summary>
    public IReadOnlyList<LlmMessage> Snapshot()
    {
        lock (this.syncLock)
        {
            return [.. this.messages];
        }
    }

    /// <summary>
    /// Returns the last <paramref name="limit"/> non-internal messages formatted for the
    /// chat history hub API. <paramref name="conversationId"/> is used to build stable
    /// <c>MessageId</c> values.
    /// </summary>
    public IReadOnlyList<HubChatMessage> GetChatHistory(string conversationId, int limit)
    {
        lock (this.syncLock)
        {
            return this.messages
                .Where(m => !m.IsInternal)
                .TakeLast(limit)
                .Select((m, i) => new HubChatMessage
                {
                    MessageId = $"{conversationId}-{i}",
                    Role = m.Role,
                    Text = m.Content ?? string.Empty,
                    Timestamp = m.Timestamp,
                })
                .ToArray();
        }
    }

    /// <summary>
    /// Trims history to keep only the last <paramref name="maxMessages"/> messages.
    /// System messages at the start are always preserved. Tool-call groups (an assistant
    /// message with <c>ToolCalls</c> followed by its <c>tool</c> result messages) are kept
    /// or dropped as an atomic unit so tool_result blocks always have a matching tool_use.
    /// </summary>
    public void Trim(int maxMessages)
    {
        lock (this.syncLock)
        {
            if (this.messages.Count <= maxMessages)
            {
                return;
            }

            var systemCount = 0;
            while (systemCount < this.messages.Count && this.messages[systemCount].Role == "system")
            {
                systemCount++;
            }

            var nonSystemCount = this.messages.Count - systemCount;
            var keepCount = maxMessages - systemCount;
            if (keepCount <= 0 || nonSystemCount <= keepCount)
            {
                return;
            }

            // First absolute index of the non-system messages we will keep.
            var startIndex = systemCount + (nonSystemCount - keepCount);

            // Walk forward past any leading tool-result messages so we don't orphan them.
            while (startIndex < this.messages.Count && this.messages[startIndex].Role == "tool")
            {
                startIndex++;
            }

            // Drop the non-system messages between the preserved system prefix and the kept tail.
            this.messages.RemoveRange(systemCount, startIndex - systemCount);
        }
    }

    /// <summary>Clears all messages, bumps <see cref="Epoch"/> and sets <see cref="LastMessageAt"/> to now (a reset is an owner action).</summary>
    public void Clear()
    {
        lock (this.syncLock)
        {
            this.messages.Clear();
            this.epoch++;
            this.LastMessageAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Atomically replaces every message with <paramref name="replacement"/> and bumps <see cref="Epoch"/>
    /// (as <see cref="Clear"/> does) but leaves <see cref="LastMessageAt"/> alone: the content is a rewrite of
    /// what was already there, not new activity.
    /// </summary>
    public void Rewrite(IReadOnlyList<LlmMessage> replacement)
    {
        lock (this.syncLock)
        {
            this.messages.Clear();
            this.messages.AddRange(replacement);
            this.epoch++;
        }
    }

    /// <summary>Removes the message that is this very object; false when it is gone (trimmed, cleared, replaced).</summary>
    public bool RemoveReference(LlmMessage message)
    {
        lock (this.syncLock)
        {
            var index = this.messages.FindIndex(m => ReferenceEquals(m, message));
            if (index < 0)
            {
                return false;
            }

            this.messages.RemoveAt(index);
            return true;
        }
    }

    /// <summary>Increments on every <see cref="Clear"/>.</summary>
    public long Epoch
    {
        get
        {
            lock (this.syncLock)
            {
                return this.epoch;
            }
        }
    }

    /// <summary>A snapshot and the epoch it was taken in, atomically.</summary>
    public (IReadOnlyList<LlmMessage> Messages, long Epoch) SnapshotWithEpoch()
    {
        lock (this.syncLock)
        {
            return ([.. this.messages], this.epoch);
        }
    }

    /// <summary>
    /// Removes the leading <paramref name="prefix"/> when the epoch matches and each message is still the same
    /// object; messages appended or glued since the snapshot stay.
    /// </summary>
    public bool RemovePrefix(IReadOnlyList<LlmMessage> prefix, long expectedEpoch)
    {
        lock (this.syncLock)
        {
            if (this.epoch != expectedEpoch || this.messages.Count < prefix.Count)
            {
                return false;
            }

            for (var i = 0; i < prefix.Count; i++)
            {
                if (!ReferenceEquals(this.messages[i], prefix[i]))
                {
                    return false;
                }
            }

            this.messages.RemoveRange(0, prefix.Count);
            return true;
        }
    }
}
