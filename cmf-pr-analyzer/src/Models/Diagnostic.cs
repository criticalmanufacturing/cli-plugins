namespace Cmf.Cli.Plugin.PrAnalyzer.Models;

public enum DiagnosticLevel
{
    Error,
    Warning,
    Note
}

public sealed record Diagnostic(
    string Tool,
    string RuleId,
    string Message,
    DiagnosticLevel Level,
    string? Path,
    int? StartLine,
    int? StartColumn,
    string? Suggestion,
    string Fingerprint,
    string? CodeAnchor = null)
{
    internal QueryCreation? QueryCreation { get; init; }

    internal string? QueryExecutionAnchor { get; init; }

    internal RoslynReference? RoslynReference { get; init; }

    public IReadOnlyList<DiagnosticOrigin> Origins { get; init; } =
        [new(Tool, RuleId, Message, Level, StartColumn, Suggestion, Fingerprint, CodeAnchor, StartLine)];

    public string SourceLabel => string.Join(", ", Origins.Select(origin => $"{origin.Tool}/{origin.RuleId}"));
}

internal sealed record QueryCreation(int Line, string CodeAnchor, string? SourceLine = null);

internal sealed record RoslynReference(string Id, string Kind);

public sealed record DiagnosticOrigin(
    string Tool,
    string RuleId,
    string Message,
    DiagnosticLevel Level,
    int? StartColumn,
    string? Suggestion,
    string Fingerprint,
    string? CodeAnchor = null,
    int? StartLine = null)
{
    internal RoslynFindingContext? RoslynContext { get; init; }
}

internal sealed record RoslynFindingContext(
    string? Severity,
    string? Snippet,
    string? Method,
    string? Endpoint,
    string? EndpointSource,
    IReadOnlyList<string> ActionGroups,
    RoslynCrossReference? CrossReference,
    RoslynLoopExposure? LoopExposure,
    RoslynEscalation? Escalation);

internal sealed record RoslynCrossReference(
    string? Kind, string? Method, string? Location, string? Endpoint, int? ExtraCount);

internal sealed record RoslynLoopExposure(
    string? Method, string? Location, IReadOnlyList<string> CallChain);

internal sealed record RoslynEscalation(
    string? BaseSeverity, IReadOnlyList<string> Reasons, int? NestedLoopDepth);
