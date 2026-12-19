using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cortex.CodeQuality;

public static class SourceMetrics
{
    public static IReadOnlyList<MetricItem> Measure(string source, string file, string project, bool isTest)
    {
        var profiles = SourceProfiles.Parse(source, file);
        var items = profiles.SelectMany(root => MeasureProfile(root, file, project, isTest));
        return items.GroupBy(item => item.Symbol, StringComparer.Ordinal)
            .Select(group => group.First() with
            {
                Complexity = group.Max(x => x.Complexity),
                CodeLines = group.Max(x => x.CodeLines),
                Parameters = group.Max(x => x.Parameters),
            }).ToArray();
    }

    public static IReadOnlyList<MetricItem> Merge(IEnumerable<MetricItem> items)
        => items.GroupBy(item => (item.Kind, item.Symbol))
            .Select(group => group.First() with
            {
                CodeLines = group.Key.Kind == "type" ? group.Sum(x => x.CodeLines) : group.Max(x => x.CodeLines),
                Complexity = group.Max(x => x.Complexity),
                Parameters = group.Max(x => x.Parameters),
                IsTest = group.All(x => x.IsTest),
            }).OrderBy(x => x.Symbol, StringComparer.Ordinal).ToArray();

    private static IReadOnlyList<MetricItem> MeasureProfile(
        SyntaxNode root, string file, string project, bool isTest)
    {
        var result = new List<MetricItem>();
        foreach (var node in root.DescendantNodes())
        {
            if (node is TypeDeclarationSyntax type)
            {
                result.Add(Create(type, "type", 0, 0));
                if (type.ParameterList is { } primary)
                {
                    var symbol = $"{SyntaxIdentity.For(type, project)}.ctor{SyntaxIdentity.Parameters(primary)}";
                    result.Add(Create(primary, "function", 1, primary.Parameters.Count) with { Symbol = symbol });
                }
            }
            else if (SyntaxIdentity.IsFunction(node))
            {
                var walker = new DecisionWalker(node);
                walker.Visit(node);
                result.Add(Create(node, "function", walker.Complexity, SyntaxIdentity.ParameterCount(node)));
            }
        }

        var globals = root.ChildNodes().OfType<GlobalStatementSyntax>().ToArray();
        if (globals.Length > 0)
        {
            var walker = new DecisionWalker(root);
            foreach (var statement in globals)
            {
                walker.Visit(statement);
            }

            var item = Create(root, "function", walker.Complexity, 1);
            result.Add(item with { Symbol = $"{project}|{file}:<Main>", CodeLines = CodeLines.Count(globals) });
        }

        return Merge(result);

        MetricItem Create(SyntaxNode node, string kind, int complexity, int parameters)
            => new(SyntaxIdentity.For(node, project), file,
                node.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                kind, isTest)
            {
                Complexity = complexity,
                CodeLines = CodeLines.Count([node]),
                Parameters = parameters,
            };
    }
}
