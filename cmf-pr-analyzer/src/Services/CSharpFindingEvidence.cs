using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

internal sealed class CSharpFindingEvidence(string repositoryRoot)
{
    private readonly Dictionary<string, ReviewFile?> files = new(StringComparer.Ordinal);

    internal (string? Execution, QueryCreation? Creation) ReadQuery(string? path, int? line, string? snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet))
        {
            return (null, null);
        }

        if (path is not null && line is > 0 and var lineNumber && GetFile(path) is { } file &&
            lineNumber <= file.Lines.Count && file.Lines[lineNumber - 1].ToString().Trim() == snippet.Trim())
        {
            var candidates = file.Executions[lineNumber].Take(2).ToArray();
            if (candidates is [var execution] && !execution.ContainsDiagnostics)
            {
                var creation = FindCreation(file, execution, ExecuteReceiver(execution) as IdentifierNameSyntax);
                return (execution.ToString(), creation);
            }
            return (null, null);
        }

        // Imported results can be processed without the original checkout. Only a
        // complete statement in the snippet can provide an anchor in that case.
        var parsed = SyntaxFactory.ParseStatement(snippet.Trim());
        var calls = parsed.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(node => ExecuteReceiver(node) is not null).Take(2).ToArray();
        return (!parsed.ContainsDiagnostics && calls is [var single] ? single.ToString() : null, null);
    }

    internal static string? ExpressionKey(string expression)
    {
        var syntax = SyntaxFactory.ParseExpression(expression.Trim().TrimEnd(';').TrimEnd());
        return syntax.ContainsDiagnostics ? null : string.Join('\u001f', syntax.DescendantTokens().Select(token => token.Text));
    }

    internal static string? ReadOccurrence(string rule, string? snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet) ||
            rule is not ("DirectEntityInstantiation" or "LoadReferenceForFkOnly" or "LevelsToLoadGreaterThanOne"))
        {
            return null;
        }

        var statement = SyntaxFactory.ParseStatement(snippet.Trim());
        if (statement.ContainsDiagnostics)
        {
            return null;
        }

        var candidates = statement.DescendantNodes().OfType<ExpressionSyntax>().Where(expression => rule switch
        {
            "DirectEntityInstantiation" => expression is ObjectCreationExpressionSyntax,
            "LevelsToLoadGreaterThanOne" => LoadDepth(expression) > 1,
            _ => expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Id" or "DefinitionId" }
        }).Take(2).ToArray();
        return candidates is [var occurrence] ? occurrence.ToString() : null;
    }

    internal static int? ReadLoadDepth(string expression) => LoadDepth(SyntaxFactory.ParseExpression(expression));

    private static int? LoadDepth(ExpressionSyntax expression)
    {
        if (expression is not InvocationExpressionSyntax invocation || invocation.ContainsDiagnostics)
        {
            return null;
        }

        var method = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax name => name.Identifier.ValueText,
            _ => null
        };
        if (method is not ("Load" or "LoadRelations" or "LoadChildren"))
        {
            return null;
        }

        var arguments = invocation.ArgumentList.Arguments;
        var depth = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == "levelsToLoad")
            ?? arguments.FirstOrDefault();
        return depth?.NameColon?.Name.Identifier.ValueText is null or "levelsToLoad" &&
            depth?.Expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.NumericLiteralExpression) &&
            int.TryParse(literal.Token.ValueText, out var value) ? value : null;
    }

    private static QueryCreation? FindCreation(ReviewFile file, InvocationExpressionSyntax execution,
        IdentifierNameSyntax? receiver)
    {
        if (receiver is null || EnclosingLoop(execution) is not { } loop ||
            file.Model.GetSymbolInfo(receiver).Symbol is not ILocalSymbol local ||
            local.DeclaringSyntaxReferences is not [{ } declaration] ||
            declaration.GetSyntax() is not VariableDeclaratorSyntax { Initializer.Value: { } initializer } ||
            EnclosingLoop(initializer)?.Span != loop.Span || initializer.SpanStart >= execution.SpanStart ||
            !IsQueryCreation(initializer))
        {
            return null;
        }

        var uses = loop.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(identifier => identifier.Identifier.ValueText == local.Name &&
                SymbolEqualityComparer.Default.Equals(file.Model.GetSymbolInfo(identifier).Symbol, local));
        // A use outside member access could rebind the local or pass it to another execution path.
        if (uses.Any(identifier => identifier.Parent is not MemberAccessExpressionSyntax member ||
            member.Expression != identifier ||
            member.Name.Identifier.ValueText == "Execute" &&
            member.Parent is InvocationExpressionSyntax other && other.Span != execution.Span))
        {
            return null;
        }

        var line = file.Lines.GetLineFromPosition(initializer.SpanStart);
        return new QueryCreation(line.LineNumber + 1, initializer.ToString(), line.ToString());
    }

    private static SyntaxNode? EnclosingLoop(SyntaxNode node) => node.Ancestors()
        .TakeWhile(parent => parent is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or
            BaseMethodDeclarationSyntax or AccessorDeclarationSyntax))
        .FirstOrDefault(parent => parent is ForStatementSyntax or CommonForEachStatementSyntax or
            WhileStatementSyntax or DoStatementSyntax);

    private static ExpressionSyntax? ExecuteReceiver(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Execute" } member
            ? member.Expression : null;

    private static bool IsQueryCreation(ExpressionSyntax expression) => expression switch
    {
        ObjectCreationExpressionSyntax { Type: var type } => IsQueryType(type),
        InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax
            {
                Name: GenericNameSyntax { Identifier.ValueText: "Create", TypeArgumentList.Arguments: [var type] }
            }
        } => IsQueryType(type),
        _ => false
    };

    private static bool IsQueryType(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax { Identifier.ValueText: "IQueryObject" or "QueryObject" } => true,
        QualifiedNameSyntax qualified => IsQueryType(qualified.Right),
        AliasQualifiedNameSyntax alias => IsQueryType(alias.Name),
        _ => false
    };

    private ReviewFile? GetFile(string path)
    {
        if (files.TryGetValue(path, out var file))
        {
            return file;
        }

        try
        {
            var fullPath = Path.GetFullPath(path, repositoryRoot);
            var relative = Path.GetRelativePath(repositoryRoot, fullPath);
            if (!Path.IsPathRooted(path) && !Path.IsPathRooted(relative) &&
                !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                Path.GetExtension(fullPath).Equals(".cs", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
            {
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(fullPath));
                var compilation = CSharpCompilation.Create(nameof(CSharpFindingEvidence), [tree]);
                var lines = tree.GetText().Lines;
                var executions = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Where(node => ExecuteReceiver(node) is not null)
                    .ToLookup(node => lines.GetLineFromPosition(node.SpanStart).LineNumber + 1);
                file = new ReviewFile(executions, lines, compilation.GetSemanticModel(tree));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A missing or unreadable checkout still supports snippet matching.
        }
        files[path] = file;
        return file;
    }

    private sealed record ReviewFile(ILookup<int, InvocationExpressionSyntax> Executions,
        Microsoft.CodeAnalysis.Text.TextLineCollection Lines, SemanticModel Model);
}
