using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>Marks a voice turn's inbound message as part of gated preemption (<see cref="HeldTurnRequest"/>, carried in its properties).</summary>
internal static class VoiceHeldTurn
{
    /// <summary><paramref name="message"/> carrying <paramref name="action"/> for turn <paramref name="turnId"/>; unchanged when there is no action.</summary>
    public static InboundMessage Mark(InboundMessage message, string turnId, HeldTurnAction? action)
    {
        if (action is not { } held)
        {
            return message;
        }

        var properties = new Dictionary<string, string>(message.Properties ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [HeldTurnRequest.TurnIdProperty] = turnId,
            [HeldTurnRequest.ActionProperty] = held.ToString(),
        };
        return message with { Properties = properties };
    }

    /// <summary>The two texts say the same words (case, punctuation, ё/е and spacing aside).</summary>
    public static bool SameWords(string first, string second)
        => string.Equals(Words(first), Words(second), StringComparison.Ordinal);

    private static string Words(string text)
    {
        var letters = text.ToUpperInvariant().Replace('Ё', 'Е').Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        return string.Join(' ', new string(letters).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
