using System.Globalization;
using System.Text;
using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>
/// Message labels for the extraction prompt: each buffered message is shown as <c>[m1]</c>, <c>[m2]</c>, …
/// (never its row id), the model answers with the labels each fact came from, and the labels are mapped back
/// to the messages' <c>msg:</c> references.
/// </summary>
internal static class ExtractionSourceLabels
{
    /// <summary>The label of the message at <paramref name="index"/> (zero-based).</summary>
    public static string Label(int index) => "m" + (index + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>The conversation block of the extraction prompt, one labelled message per paragraph.</summary>
    public static string BuildConversation(IReadOnlyList<ExtractionEntry> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var builder = new StringBuilder();
        builder.AppendLine("Conversation to analyze:");
        builder.AppendLine();
        for (var i = 0; i < messages.Count; i++)
        {
            var roleLabel = messages[i].Role == "user" ? "User" : "Assistant";
            var sanitized = ConversationPreprocessor.SanitizeForLlm(messages[i].Content);
            builder.AppendLine(CultureInfo.InvariantCulture, $"[{Label(i)}] {roleLabel}: {sanitized}");
            builder.AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>
    /// The <c>msg:</c> references behind <paramref name="labels"/>. Unknown labels and messages that were never
    /// stored are skipped; when nothing is left, every stored user message of the batch is the source.
    /// </summary>
    public static IReadOnlyList<string> Resolve(IReadOnlyList<string>? labels, IReadOnlyList<ExtractionEntry> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var resolved = new List<string>();
        foreach (var label in labels ?? [])
        {
            if (TryIndex(label, out var index) && index < messages.Count && messages[index].SourceRef is { } reference)
            {
                resolved.Add(reference);
            }
        }

        if (resolved.Count == 0)
        {
            resolved.AddRange(messages.Where(m => m.Role == "user" && m.SourceRef is not null).Select(m => m.SourceRef!));
        }

        return MemorySources.Merge(null, resolved);
    }

    private static bool TryIndex(string? label, out int index)
    {
        index = -1;
        var text = label?.Trim().Trim('[', ']').Trim();
        if (text is null || text.Length < 2 || (text[0] != 'm' && text[0] != 'M'))
        {
            return false;
        }

        if (!int.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
        {
            return false;
        }

        index = number - 1;
        return true;
    }
}
