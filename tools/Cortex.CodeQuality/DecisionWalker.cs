using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cortex.CodeQuality;

internal sealed class DecisionWalker(SyntaxNode root) : CSharpSyntaxWalker
{
    public int Complexity { get; private set; } = 1;

    public override void Visit(SyntaxNode? node)
    {
        if (node is null || (node != root && (SyntaxIdentity.IsFunction(node) || node is TypeDeclarationSyntax)))
        {
            return;
        }

        this.Complexity += BranchDecisions(node) + ExpressionDecisions(node);
        base.Visit(node);
    }

    private static int BranchDecisions(SyntaxNode node) => node switch
    {
        IfStatementSyntax or ConditionalExpressionSyntax or CatchClauseSyntax => 1,
        WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax => 1,
        CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax or WhenClauseSyntax => 1,
        SwitchExpressionArmSyntax arm when arm.Pattern is not DiscardPatternSyntax => 1,
        _ => 0,
    };

    private static int ExpressionDecisions(SyntaxNode node) => node switch
    {
        BinaryExpressionSyntax binary when IsDecision(binary.Kind()) => 1,
        AssignmentExpressionSyntax assignment when assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression) => 1,
        BinaryPatternSyntax or ConditionalAccessExpressionSyntax => 1,
        _ => 0,
    };

    private static bool IsDecision(SyntaxKind kind)
        => kind is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or SyntaxKind.CoalesceExpression;
}
