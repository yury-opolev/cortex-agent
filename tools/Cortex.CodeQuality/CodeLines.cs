using Microsoft.CodeAnalysis;

namespace Cortex.CodeQuality;

internal static class CodeLines
{
    public static int Count(IEnumerable<SyntaxNode> nodes)
    {
        var lines = new HashSet<int>();
        foreach (var node in nodes)
        {
            var text = node.SyntaxTree.GetText();
            foreach (var token in node.DescendantTokens())
            {
                if (token.Span.IsEmpty)
                {
                    continue;
                }

                var start = text.Lines.GetLineFromPosition(token.SpanStart).LineNumber;
                var end = text.Lines.GetLineFromPosition(token.Span.End - 1).LineNumber;
                for (var line = start; line <= end; line++)
                {
                    if (!string.IsNullOrWhiteSpace(text.Lines[line].ToString()))
                    {
                        lines.Add(line);
                    }
                }
            }
        }

        return lines.Count;
    }
}
