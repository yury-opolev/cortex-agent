using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// The Bridge → Agent actions a voice turn can take when the user takes the floor, shared by the
/// legacy turn arbiter (<see cref="DiscordVoiceHandler.BuildArbiterCallbacks"/>) and the Pipecat
/// engine. Both are best effort: one retry, then a warning; they never throw.
/// </summary>
internal static partial class VoiceAgentActions
{
    /// <summary>Cancels the in-flight agent generation of the voice conversation.</summary>
    public static async Task AbortGenerationAsync(
        ILogger logger, string conversationId, Func<string, Task> onAbortGeneration, string reason)
    {
        LogHoldBackCancel(logger, reason);
        try
        {
            await onAbortGeneration(conversationId).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best-effort cross-process abort; never throw out of the actuator
        catch (Exception ex)
        {
            try
            {
                await onAbortGeneration(conversationId).ConfigureAwait(false);
            }
            catch (Exception retryEx)
            {
                LogHoldBackAbortFailed(logger, conversationId, retryEx.Message);
                return;
            }

            LogHoldBackAbortRetried(logger, conversationId, ex.Message);
        }
#pragma warning restore CA1031
    }

    /// <summary>Records what the user actually heard (ending with "…") as the truncated assistant turn.</summary>
    public static Task CommitInterruptAsync(
        ILogger logger, string conversationId, Func<TurnInterruptedNotification, Task> onTurnInterrupted, PlaybackProgress progress)
        => SendInterruptedAsync(logger, conversationId, onTurnInterrupted, PlaybackTruncation.BuildPlayedText(progress));

    /// <summary>Records that nothing of the reply was heard (empty played text).</summary>
    public static Task CommitUnheardAsync(
        ILogger logger, string conversationId, Func<TurnInterruptedNotification, Task> onTurnInterrupted)
        => SendInterruptedAsync(logger, conversationId, onTurnInterrupted, string.Empty);

    /// <summary>A finished reply that speech synthesis did not (fully) deliver: history keeps only what was heard.</summary>
    public static Task CommitSpeechLostAsync(
        ILogger logger, string conversationId, Func<TurnInterruptedNotification, Task> onTurnInterrupted, string playedText)
        => SendInterruptedAsync(
            logger,
            conversationId,
            onTurnInterrupted,
            string.IsNullOrWhiteSpace(playedText)
                ? "[nothing was heard: speech synthesis failed]"
                : PlaybackTruncation.BuildPlayedText(new PlaybackProgress([playedText], null, 0.0)));

    private static async Task SendInterruptedAsync(
        ILogger logger, string conversationId, Func<TurnInterruptedNotification, Task> onTurnInterrupted, string playedText)
    {
        var notification = new TurnInterruptedNotification
        {
            ConversationId = conversationId,
            PlayedText = playedText,
        };
        LogBargeInCommitted(logger, playedText.Length);
        try
        {
            await onTurnInterrupted(notification).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best-effort; a lost notification only makes one turn's history optimistic
        catch (Exception ex)
        {
            try
            {
                await onTurnInterrupted(notification).ConfigureAwait(false);
            }
            catch (Exception retryEx)
            {
                LogBargeInSendFailed(logger, conversationId, retryEx.Message);
                return;
            }

            LogBargeInSendRetried(logger, conversationId, ex.Message);
        }
#pragma warning restore CA1031
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: hold-back cancel ({Reason}) — aborting in-flight Agent generation")]
    private static partial void LogHoldBackCancel(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: hold-back abort retried after error conv={ConversationId}: {ErrorMessage}")]
    private static partial void LogHoldBackAbortRetried(ILogger logger, string conversationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: hold-back abort failed (both attempts) conv={ConversationId}: {ErrorMessage}")]
    private static partial void LogHoldBackAbortFailed(ILogger logger, string conversationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: barge-in committed, playedText={PlayedTextChars} chars — sending OnTurnInterrupted")]
    private static partial void LogBargeInCommitted(ILogger logger, int playedTextChars);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: OnTurnInterrupted retried after error conv={ConversationId}: {ErrorMessage}")]
    private static partial void LogBargeInSendRetried(ILogger logger, string conversationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: OnTurnInterrupted failed (both attempts) conv={ConversationId}: {ErrorMessage} — that turn's Agent history stays optimistic")]
    private static partial void LogBargeInSendFailed(ILogger logger, string conversationId, string errorMessage);
}
