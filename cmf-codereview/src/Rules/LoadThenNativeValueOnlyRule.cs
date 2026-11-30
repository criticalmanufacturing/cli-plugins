using Cmf.Cli.Plugin.CodeReview.Enums;
using Cmf.Cli.Plugin.CodeReview.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cmf.Cli.Plugin.CodeReview.Rules;

/// <summary>Finds repeated entity loads with visible prior-load evidence and only native-value reads afterward.</summary>
public sealed class LoadThenNativeValueOnlyRule : IReviewRule
{
    public const string RuleName = "LoadThenNativeValueOnly";
    private const string Fix = "The same receiver was loaded immediately beforehand. Remove the repeated Load if no refresh is intended; keep intentional refreshes.";
    public IEnumerable<string> EscalatableRuleNames => [RuleName];

    public IEnumerable<RuleMatch> FindMatches(RuleFileContext context)
    {
        var project = context.ProjectRepository?.ForFile(context.FilePath);
        if (project is null || !project.Compilation.ContainsSyntaxTree(context.Root.SyntaxTree)) yield break;
        var model = project.Compilation.GetSemanticModel(context.Root.SyntaxTree);
        var candidates = context.Root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => IsCandidate(call, model)).ToHashSet();
        if (candidates.Count == 0) yield break;
        var loopRule = new LoopSensitiveCallRule(RuleName, (call, _) => candidates.Contains(call),
            "Repeated load followed only by native-value reads", Fix, Fix);
        foreach (var match in loopRule.FindMatches(context)) yield return match with { RuleName = RuleName };
        foreach (var call in candidates)
        {
            var line = CodeReviewSyntaxTree.StartLine(call);
            if (context.LoopState.Lines.Contains(line) && !context.LoopState.SingleExecutionLines.Contains(line)) continue;
            var method = context.GetMethodNameForLine(line);
            if (method is not null && context.GetLoopExposure(method)?.Kind == LoopExposure.CalledFromLoopKind) continue;
            yield return new RuleMatch(RuleName, line, Severity.Medium,
                "The same entity was loaded immediately beforehand, and subsequent uses are only GetNativeValue reads; review whether the repeated Load is necessary.", Fix);
        }
    }

    private static SyntaxNode? Scope(SyntaxNode node) => node.Ancestors().FirstOrDefault(n =>
        n is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax or AccessorDeclarationSyntax);

    private static bool IsCandidate(InvocationExpressionSyntax load, SemanticModel model)
    {
        if (load.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Load" } member ||
            load.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax } ||
            member.Expression.DescendantNodesAndSelf().Any(n => n is InvocationExpressionSyntax or ConditionalAccessExpressionSyntax) ||
            model.GetTypeInfo(member.Expression).Type is not INamedTypeSymbol type || !IsEntity(type) || Scope(load) is not { } scope) return false;
        var receiver = member.Expression;
        var root = Root(receiver);
        if (root is null || model.GetSymbolInfo(root).Symbol is not { } rootSymbol ||
            model.GetSymbolInfo(receiver).Symbol is not { } receiverSymbol) return false;
        bool Same(ExpressionSyntax expression) => SyntaxFactory.AreEquivalent(receiver, expression) &&
            SymbolEqualityComparer.Default.Equals(receiverSymbol, model.GetSymbolInfo(expression).Symbol) &&
            Root(expression) is { } otherRoot && SymbolEqualityComparer.Default.Equals(rootSymbol, model.GetSymbolInfo(otherRoot).Symbol);
        bool RootUse(SyntaxNode node) => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id =>
            SymbolEqualityComparer.Default.Equals(rootSymbol, model.GetSymbolInfo(id).Symbol));
        // Native-only use does not establish availability, including for parameters and new objects.
        if (!IsStableReceiver(receiver, model) || !WasLoadedImmediatelyBefore(load, model, Same)) return false;
        // A direct alias or escape anywhere in this callable defeats the local usage proof.
        if (scope.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(v => v.Initializer?.Value is { } value && Same(Unwrap(value))) ||
            scope.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => Same(Unwrap(a.Right))) ||
            scope.DescendantNodes().OfType<InitializerExpressionSyntax>().Any(i => i.Expressions.Any(e => Same(Unwrap(e)))) ||
            scope.DescendantNodes().OfType<ExpressionSyntax>().Any(e => Same(e) && Scope(e) != scope) ||
            scope.DescendantNodes().OfType<ArgumentSyntax>().Any(a => Unwrap(a.Expression) is IdentifierNameSyntax id &&
                SymbolEqualityComparer.Default.Equals(rootSymbol, model.GetSymbolInfo(id).Symbol))) return false;
        var later = scope.DescendantNodes().Where(n => n.SpanStart > load.Span.End).ToList();
        if (later.OfType<AssignmentExpressionSyntax>().Any(a => RootUse(a.Left)) ||
            later.OfType<ArgumentSyntax>().Any(a => a.RefKindKeyword.Kind() != SyntaxKind.None && RootUse(a)) ||
            later.OfType<PrefixUnaryExpressionSyntax>().Any(a => RootUse(a) && (a.IsKind(SyntaxKind.PreIncrementExpression) || a.IsKind(SyntaxKind.PreDecrementExpression))) ||
            later.OfType<InvocationExpressionSyntax>().Any(c => c.Expression is MemberAccessExpressionSyntax m && RootUse(m.Expression) &&
                !m.Expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(Same)) ||
            later.OfType<PostfixUnaryExpressionSyntax>().Any(a => RootUse(a))) return false;
        var reads = 0;
        foreach (var expression in later.OfType<ExpressionSyntax>().Where(Same))
        {
            if (Scope(expression) != scope || expression.Parent is not MemberAccessExpressionSyntax access || access.Expression != expression ||
                access.Parent is not InvocationExpressionSyntax call || call.Expression != access ||
                model.GetSymbolInfo(call).Symbol is not IMethodSymbol { Name: "GetNativeValue", TypeArguments.Length: 1, ReducedFrom: null }) return false;
            reads++;
        }
        return reads > 0;
    }

    private static bool WasLoadedImmediatelyBefore(InvocationExpressionSyntax load, SemanticModel model, Func<ExpressionSyntax, bool> sameReceiver)
    {
        if (load.ArgumentList.Arguments.Count != 0 ||
            model.GetSymbolInfo(load).Symbol is not IMethodSymbol { IsStatic: false, ReducedFrom: null, ReturnsVoid: true, Arity: 0 } method ||
            load.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax block } statement) return false;
        var index = block.Statements.IndexOf(statement);
        return index > 0 && block.Statements[index - 1] is ExpressionStatementSyntax
        {
            Expression: InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Load" } previousMember,
                ArgumentList.Arguments.Count: 0
            } previous
        } && sameReceiver(previousMember.Expression) &&
            SymbolEqualityComparer.Default.Equals(method, model.GetSymbolInfo(previous).Symbol);
    }

    private static bool IsStableReceiver(ExpressionSyntax receiver, SemanticModel model) => Unwrap(receiver) switch
    {
        IdentifierNameSyntax name => model.GetSymbolInfo(name).Symbol is
            ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol { RefKind: RefKind.None } or IFieldSymbol { IsReadOnly: true },
        MemberAccessExpressionSyntax member => model.GetSymbolInfo(member).Symbol is IFieldSymbol { IsReadOnly: true } &&
            IsStableReceiver(member.Expression, model),
        _ => false
    };

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression) => expression is ParenthesizedExpressionSyntax p ? Unwrap(p.Expression) : expression;
    private static IdentifierNameSyntax? Root(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax id => id,
        MemberAccessExpressionSyntax member => Root(member.Expression),
        _ => null
    };

    private static bool IsEntity(INamedTypeSymbol type)
    {
        var hierarchy = new List<INamedTypeSymbol>();
        for (var current = type; current is not null; current = current.BaseType) hierarchy.Add(current);
        hierarchy.AddRange(type.AllInterfaces);
        return !hierarchy.Any(t => t.TypeKind == TypeKind.Error) && hierarchy.Any(t => t.ToDisplayString() is
            "Cmf.Foundation.BusinessObjects.EntityBase" or "Cmf.Foundation.BusinessObjects.Abstractions.IEntityBase");
    }
}
