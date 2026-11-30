using System.Globalization;
using System.Text;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>Fits whole lines into a section budget.</summary>
public static class StateLines
{
    /// <summary>Room kept for the <c>(+N more)</c> line while more lines remain.</summary>
    private const int MoreReserve = 16;

    /// <summary>
    /// Takes lines in order while both <paramref name="maxItems"/> and <paramref name="budgetChars"/>
    /// allow, then appends <c>(+N more)</c> for the rest. Never cuts a line.
    /// </summary>
    public static (string Body, int Omitted) Fit(IReadOnlyList<string> lines, int budgetChars, int maxItems)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var builder = new StringBuilder();
        var taken = 0;
        foreach (var line in lines)
        {
            if (taken >= maxItems)
            {
                break;
            }

            var needed = (builder.Length == 0 ? 0 : 1) + line.Length;
            var reserve = lines.Count - taken - 1 > 0 ? MoreReserve : 0;
            if (builder.Length + needed + reserve > budgetChars)
            {
                break;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(line);
            taken++;
        }

        var omitted = lines.Count - taken;
        if (omitted > 0)
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(CultureInfo.InvariantCulture, $"(+{omitted} more)");
        }

        return (builder.ToString(), omitted);
    }
}
