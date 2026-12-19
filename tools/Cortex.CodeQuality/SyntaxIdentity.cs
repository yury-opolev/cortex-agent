using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cortex.CodeQuality;

internal static class SyntaxIdentity
{
    public static bool IsFunction(SyntaxNode node)
        => node is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax
            or AnonymousFunctionExpressionSyntax
            || node is ArrowExpressionClauseSyntax { Parent: BasePropertyDeclarationSyntax };

    public static string For(SyntaxNode node, string project)
    {
        var scopes = node.AncestorsAndSelf().Reverse().Select(Segment).Where(s => s.Length > 0);
        return $"{project}|{string.Join(".", scopes)}";
    }

    public static string Parameters(BaseParameterListSyntax? list)
        => $"({string.Join(",", list?.Parameters.Select(p => $"{p.Modifiers}{p.Type}".Replace(" ", string.Empty, StringComparison.Ordinal)) ?? [])})";

    public static int ParameterCount(SyntaxNode node) => node switch
    {
        BaseMethodDeclarationSyntax method => method.ParameterList.Parameters.Count,
        LocalFunctionStatementSyntax local => local.ParameterList.Parameters.Count,
        ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList.Parameters.Count,
        SimpleLambdaExpressionSyntax => 1,
        AnonymousMethodExpressionSyntax anonymous => anonymous.ParameterList?.Parameters.Count ?? 0,
        _ => 0,
    };

    private static string Segment(SyntaxNode node) => node switch
    {
        BaseNamespaceDeclarationSyntax scope => scope.Name.ToString(),
        TypeDeclarationSyntax type => TypeName(type),
        MethodDeclarationSyntax method => $"{method.ExplicitInterfaceSpecifier}{method.Identifier.ValueText}"
            + $"{Arity(method.TypeParameterList)}{Parameters(method.ParameterList)}",
        ConstructorDeclarationSyntax constructor => $".ctor{Parameters(constructor.ParameterList)}",
        DestructorDeclarationSyntax destructor => $".dtor{Parameters(destructor.ParameterList)}",
        LocalFunctionStatementSyntax local => $"{local.Identifier.ValueText}{Arity(local.TypeParameterList)}{Parameters(local.ParameterList)}",
        _ => OtherSegment(node),
    };

    private static string OtherSegment(SyntaxNode node) => node switch
    {
        PropertyDeclarationSyntax property => property.Identifier.ValueText,
        IndexerDeclarationSyntax indexer => $"this{Parameters(indexer.ParameterList)}",
        AccessorDeclarationSyntax accessor => accessor.Keyword.ValueText,
        OperatorDeclarationSyntax op => $"operator{op.OperatorToken}{Parameters(op.ParameterList)}",
        ConversionOperatorDeclarationSyntax conversion => $"operator{conversion.Type}{Parameters(conversion.ParameterList)}",
        AnonymousFunctionExpressionSyntax lambda => $"lambda-{Hash(lambda)}",
        ArrowExpressionClauseSyntax { Parent: BasePropertyDeclarationSyntax } => "get",
        _ => string.Empty,
    };

    private static string Hash(SyntaxNode node)
    {
        var tokens = string.Join(" ", node.DescendantTokens().Select(t => t.Text));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tokens)))[..16];
    }

    private static string Arity(TypeParameterListSyntax? parameters)
        => parameters is null ? string.Empty : $"`{parameters.Parameters.Count}";

    private static string TypeName(TypeDeclarationSyntax type)
    {
        var name = $"{type.Identifier.ValueText}{Arity(type.TypeParameterList)}";
        return type.Modifiers.Any(token => token.IsKind(SyntaxKind.FileKeyword))
            ? $"{name}@{type.SyntaxTree.FilePath}" : name;
    }
}
