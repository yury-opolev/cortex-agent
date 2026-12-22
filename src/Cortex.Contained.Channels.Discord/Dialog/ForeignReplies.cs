using System.Text;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// Replies of generations no dialog turn asked for (a subagent follow-up, a finished coding task): their
/// streamed text is collected per correlation id and taken when a segment or the reply ends, to be spoken.
/// </summary>
internal sealed class ForeignReplies
{
    private const int MaxOpen = 16;

    private readonly Lock gate = new();
    private readonly Dictionary<string, StringBuilder> open = new(StringComparer.Ordinal);

    public void Append(string correlationId, string chunk)
    {
        lock (this.gate)
        {
            if (!this.open.TryGetValue(correlationId, out var text))
            {
                if (this.open.Count >= MaxOpen)
                {
                    this.open.Clear();
                }

                this.open[correlationId] = text = new StringBuilder();
            }

            text.Append(chunk);
        }
    }

    /// <summary>The collected text (forgotten), or null when there is nothing to say.</summary>
    public string? Take(string correlationId)
    {
        lock (this.gate)
        {
            if (!this.open.Remove(correlationId, out var text))
            {
                return null;
            }

            var reply = text.ToString().Trim();
            return reply.Length > 0 ? reply : null;
        }
    }
}
