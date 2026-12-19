using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cortex.CodeQuality;

internal static class SourceProfiles
{
    public static IReadOnlyList<SyntaxNode> Parse(string source, string file)
    {
        var initial = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var conditions = initial.GetRoot().DescendantTrivia(descendIntoTrivia: true)
            .Select(t => t.GetStructure()).Select(Condition).OfType<ExpressionSyntax>();
        var names = conditions.SelectMany(c => c.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            .Select(n => n.Identifier.ValueText).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (names.Length > 8)
        {
            throw new InvalidDataException($"{file}: more than eight conditional symbols; split the source for exhaustive analysis.");
        }

        var roots = new List<SyntaxNode>();
        for (var mask = 0; mask < (1 << names.Length); mask++)
        {
            var symbols = names.Where((_, index) => (mask & (1 << index)) != 0);
            var options = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: symbols);
            var tree = CSharpSyntaxTree.ParseText(source, options, path: file);
            var error = tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (error is not null)
            {
                throw new InvalidDataException(error.ToString());
            }

            roots.Add(tree.GetRoot());
        }

        return roots;
    }

    private static ExpressionSyntax? Condition(SyntaxNode? directive) => directive switch
    {
        IfDirectiveTriviaSyntax condition => condition.Condition,
        ElifDirectiveTriviaSyntax condition => condition.Condition,
        _ => null,
    };
}
