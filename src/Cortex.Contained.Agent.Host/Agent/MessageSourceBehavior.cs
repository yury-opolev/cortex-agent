using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Per-<see cref="AgentMessageSource"/> processing policy. Centralizes the source-conditional
/// behavior that was previously scattered across <c>AgentRuntime.ProcessQueuedMessageAsync</c>
/// and the mid-turn pending-message drain.
/// </summary>
internal sealed record MessageSourceBehavior(
    bool RunInEphemeralSession,
    bool IsInternalToHistory,
    bool UseProactiveDelivery,
    bool HandlesSlashCommands,
    bool SetsConversationTitleFromText,
    bool RunsMemoryExtraction,
    string? PendingInjectionLabelPrefix,
    LlmMessageType PendingInjectionMessageType,
    bool UsesFocusedComposer = false,
    bool RecordsOutcomeInConversation = false,
    bool RequiresReplyOutcome = false,
    bool IsExternalInbound = false)
{
    /// <summary>Resolves the behavior policy for a message source.</summary>
    public static MessageSourceBehavior For(AgentMessageSource source) => source switch
    {
        AgentMessageSource.User => new(
            RunInEphemeralSession: false,
            IsInternalToHistory: false,
            UseProactiveDelivery: false,
            HandlesSlashCommands: true,
            SetsConversationTitleFromText: true,
            RunsMemoryExtraction: true,
            PendingInjectionLabelPrefix: null,
            PendingInjectionMessageType: LlmMessageType.Normal,

            // A directed owner message (the Bridge already filters to DMs, mentions and voice) must end with exactly one recorded outcome.
            RequiresReplyOutcome: true),
        AgentMessageSource.ScheduledTask => new(
            RunInEphemeralSession: true,
            IsInternalToHistory: true,
            UseProactiveDelivery: true,
            HandlesSlashCommands: false,
            SetsConversationTitleFromText: false,
            RunsMemoryExtraction: false,
            PendingInjectionLabelPrefix: "[Scheduled Task] ",
            PendingInjectionMessageType: LlmMessageType.ScheduledTaskInstruction),
        // A fired timer runs in the conversation that created it — NOT ephemeral, unlike
        // ScheduledTask — so the intent is evaluated against the live session state. Internal to
        // history (the user sees whatever the model decides to say, not the instruction) and
        // proactively delivered, because nobody is waiting on a turn when it fires.
        AgentMessageSource.SessionTimer => new(
            RunInEphemeralSession: false,
            IsInternalToHistory: true,
            UseProactiveDelivery: true,
            HandlesSlashCommands: false,
            SetsConversationTitleFromText: false,
            RunsMemoryExtraction: false,
            PendingInjectionLabelPrefix: "[Timer] ",
            PendingInjectionMessageType: LlmMessageType.ScheduledTaskInstruction,

            // A fired timer is answered by a focused run over a bounded tail of the conversation
            // rather than by appending an instruction to it as though the user had typed one. That
            // run uses a throwaway session of its own, so RunInEphemeralSession — which means
            // "start from an EMPTY session" — stays false. The run is discarded, so whatever the
            // agent decides to say is written back explicitly.
            UsesFocusedComposer: true,
            RecordsOutcomeInConversation: true),
        AgentMessageSource.SubagentCompletion => new(
            RunInEphemeralSession: false,
            IsInternalToHistory: true,
            UseProactiveDelivery: false,
            HandlesSlashCommands: false,
            SetsConversationTitleFromText: false,
            RunsMemoryExtraction: false,
            PendingInjectionLabelPrefix: "[Background Task Completed] ",
            PendingInjectionMessageType: LlmMessageType.ScheduledTaskInstruction),
        // CodingAgentInjection (and any future source): non-user injected message — NOT internal,
        // not ephemeral, normal delivery, no slash/title/extraction, no pending prefix, instruction type.
        _ => new(
            RunInEphemeralSession: false,
            IsInternalToHistory: false,
            UseProactiveDelivery: false,
            HandlesSlashCommands: false,
            SetsConversationTitleFromText: false,
            RunsMemoryExtraction: false,
            PendingInjectionLabelPrefix: null,
            PendingInjectionMessageType: LlmMessageType.ScheduledTaskInstruction,

            // Visible to the agent and in the chat UI, but stored distinctly: it is not the owner's text.
            IsExternalInbound: true),
    };
}
