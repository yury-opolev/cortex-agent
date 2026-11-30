using System.Globalization;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>A number read from text.</summary>
/// <param name="End">Offset just past the number.</param>
/// <param name="Value">The parsed value.</param>
/// <param name="Step">Its displayed resolution (1 for integers, 0.1 for one decimal, 0.5 for ½).</param>
internal readonly record struct NumberToken(int End, double Value, double Step);

/// <summary>
/// Reads numbers written the English or the Danish way (spec §3): <c>,</c> or <c>.</c> followed by a group that is
/// not three digits is a decimal separator; three-digit groups after <c>,</c>, <c>.</c> or a (thin) space are
/// thousands; a leading <c>0</c> group is always decimal; when both <c>,</c> and <c>.</c> occur, the last one is decimal.
/// </summary>
internal static class NumberText
{
    /// <summary>Spaces allowed between thousands groups.</summary>
    public static bool IsGroupSpace(char c) => c is ' ' or '\u00A0' or '\u202F' or '\u2009';

    /// <summary>Reads the number that starts at <paramref name="start"/> (a digit), using only free characters.</summary>
    public static NumberToken? Read(string text, int start, bool[] taken)
    {
        var groups = new List<(int Start, int Length)>(4);
        var separators = new List<char>(3);
        var first = Digits(text, start, taken);
        if (first == 0)
        {
            return null;
        }

        groups.Add((start, first));
        var i = start + first;
        while (i + 1 < text.Length && !taken[i] && (text[i] is ',' or '.' || IsGroupSpace(text[i])) && char.IsAsciiDigit(text[i + 1]))
        {
            var next = Digits(text, i + 1, taken);
            if (next == 0)
            {
                break;
            }

            var spaced = IsGroupSpace(text[i]);
            if (spaced && (next != 3 || groups.Exists(g => g.Length > 3) || separators.Exists(s => s is ',' or '.')))
            {
                break;
            }

            separators.Add(spaced ? ' ' : text[i]);
            groups.Add((i + 1, next));
            i += 1 + next;
        }

        var token = Interpret(text, groups, separators);
        if (token.Step == 1 && token.End < text.Length && text[token.End] == '½' && !taken[token.End])
        {
            return new NumberToken(token.End + 1, token.Value + 0.5, 0.5);
        }

        return token;
    }

    private static NumberToken Interpret(string text, List<(int Start, int Length)> groups, List<char> separators)
    {
        if (separators.Count == 0)
        {
            return Integer(text, groups, 1);
        }

        var last = separators[^1];
        var lastGroup = groups[^1];
        var mixed = separators.Take(separators.Count - 1).Any(s => s != last);
        var leadingZero = groups[0].Length == 1 && text[groups[0].Start] == '0';
        var decimalPoint = last is ',' or '.'
            && (mixed || lastGroup.Length != 3 || leadingZero || (groups.Count == 2 && groups[0].Length > 3));
        if (decimalPoint)
        {
            var integerGroups = groups.Count - 1;
            if (!IsThousands(groups, integerGroups) || separators.Take(integerGroups - 1).Any(s => s == last))
            {
                return Integer(text, groups, 1);
            }

            var whole = Concat(text, groups, integerGroups);
            var fraction = text.Substring(lastGroup.Start, lastGroup.Length);
            var value = double.Parse(whole + "." + fraction, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            return new NumberToken(lastGroup.Start + lastGroup.Length, value, Math.Pow(10, -lastGroup.Length));
        }

        if (!IsThousands(groups, groups.Count) || separators.Distinct().Count() > 1)
        {
            return Integer(text, groups, 1);
        }

        return Integer(text, groups, groups.Count);
    }

    private static bool IsThousands(List<(int Start, int Length)> groups, int count) =>
        count == 1 || (groups[0].Length <= 3 && groups.Take(count).Skip(1).All(g => g.Length == 3));

    private static NumberToken Integer(string text, List<(int Start, int Length)> groups, int count)
    {
        var end = groups[count - 1].Start + groups[count - 1].Length;
        var value = double.Parse(Concat(text, groups, count), NumberStyles.None, CultureInfo.InvariantCulture);
        return new NumberToken(end, value, 1);
    }

    private static string Concat(string text, List<(int Start, int Length)> groups, int count) =>
        string.Concat(groups.Take(count).Select(g => text.AsSpan(g.Start, g.Length).ToString()));

    private static int Digits(string text, int start, bool[] taken)
    {
        var i = start;
        while (i < text.Length && char.IsAsciiDigit(text[i]) && !taken[i])
        {
            i++;
        }

        return i - start;
    }
}
