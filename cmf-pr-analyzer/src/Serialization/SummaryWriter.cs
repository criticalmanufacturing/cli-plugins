using System.Net;
using System.Text;
using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Serialization;

public enum SummaryFormat
{
    Markdown,
    Html
}

public sealed record ReviewReportContext(
    string? PullRequestId = null, string? SourceCommit = null, int? Iteration = null,
    Uri? RepositoryUrl = null, Uri? ArtifactsUrl = null, DiagnosticLevel? FailOn = null, OfficialAiPolicyInfo? AiPolicy = null)
{
    internal string Scope
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(PullRequestId))
            {
                parts.Add($"PR #{PullRequestId}");
            }
            if (Iteration is int iteration)
            {
                parts.Add($"iteration {iteration}");
            }
            if (!string.IsNullOrWhiteSpace(SourceCommit))
            {
                parts.Add($"commit {SourceCommit[..Math.Min(SourceCommit.Length, 12)]}");
            }

            return string.Join(" · ", parts);
        }
    }

    internal Uri? SourceLink(Diagnostic finding)
    {
        if (!IsWebLink(RepositoryUrl) || string.IsNullOrWhiteSpace(SourceCommit) || string.IsNullOrWhiteSpace(finding.Path))
        {
            return null;
        }

        var path = Uri.EscapeDataString("/" + finding.Path.TrimStart('/'));
        var line = finding.StartLine is > 0
            ? $"&line={finding.StartLine}&lineEnd={finding.StartLine + 1L}&lineStartColumn=1&lineEndColumn=1&lineStyle=plain"
            : "";
        return new Uri($"{RepositoryUrl!.GetLeftPart(UriPartial.Path)}?path={path}&version=GC{Uri.EscapeDataString(SourceCommit)}{line}");
    }

    internal static bool IsWebLink(Uri? uri) =>
        uri is { IsAbsoluteUri: true, UserInfo.Length: 0 } && uri.Scheme is "http" or "https";
}

public static class SummaryWriter
{
    public static string Serialize(IReadOnlyCollection<Diagnostic> diagnostics, SummaryFormat format,
        IReadOnlyCollection<AnalyzerRun>? analyzerRuns = null, ReviewReportContext? context = null) =>
        format == SummaryFormat.Html
            ? HtmlSummaryWriter.Serialize(diagnostics, analyzerRuns ?? [], context ?? new())
            : BuildMarkdown(diagnostics, analyzerRuns ?? [], context ?? new());

    public static string SerializePullRequest(IReadOnlyCollection<Diagnostic> changedLineFindings,
        IReadOnlyCollection<Diagnostic> diagnostics, IReadOnlyCollection<AnalyzerRun> runs, ReviewReportContext context) =>
        BuildMarkdown(diagnostics, runs, context, changedLineFindings);

    public static void Write(string path, IReadOnlyCollection<Diagnostic> diagnostics, SummaryFormat format,
        IReadOnlyCollection<AnalyzerRun>? analyzerRuns = null, ReviewReportContext? context = null)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, Serialize(diagnostics, format, analyzerRuns, context));
    }

    public static string SerializeTerminal(IReadOnlyCollection<Diagnostic> diagnostics,
        IReadOnlyCollection<AnalyzerRun> runs, ReviewReportContext context, string? htmlPath, string sarifPath)
    {
        var builder = new StringBuilder();
        builder.AppendLine("CMF code review");
        if (context.Scope.Length > 0)
        {
            builder.AppendLine(PlainLine(context.Scope));
        }
        builder.AppendLine($"{Outcome(diagnostics, runs, context)} {Counts(diagnostics)}.");
        builder.AppendLine(FindingPolicy(context));
        if (context.AiPolicy is { } policy)
        {
            builder.AppendLine(DescribePolicy(policy));
        }
        foreach (var run in runs)
        {
            builder.AppendLine($"  {PlainLine(run.Describe())}");
        }
        AppendTerminalPriorities(builder, Priorities(diagnostics, aiOnly: false).Take(3), "Start here");
        AppendTerminalPriorities(builder, Priorities(diagnostics, aiOnly: true).Take(1), "AI-only suggestions to review");
        if (htmlPath is not null)
        {
            builder.AppendLine($"HTML report: {PlainLine(htmlPath)}");
        }
        builder.AppendLine($"SARIF: {PlainLine(sarifPath)}");
        return builder.ToString();
    }

    internal static string Outcome(IReadOnlyCollection<Diagnostic> diagnostics, IReadOnlyCollection<AnalyzerRun> runs,
        ReviewReportContext context, int? changedLineCount = null)
    {
        if (runs.Any(run => run.Status == AnalyzerRunStatus.Failed))
        {
            return "An analyzer failed. Check its status before relying on coverage.";
        }

        var partial = runs.Any(run => run.Status == AnalyzerRunStatus.Partial);
        var threshold = ReachesFailureThreshold(diagnostics, context)
            ? $"The configured failure threshold ({context.FailOn}) was reached."
            : "";
        if (partial)
        {
            return $"Analysis is incomplete. Check analyzer coverage. {threshold}".TrimEnd();
        }
        if (threshold.Length > 0)
        {
            return threshold;
        }
        return (changedLineCount ?? diagnostics.Count) > 0
            ? "Review the priorities below."
            : changedLineCount is null ? "No findings reported." : "No findings on verified lines in the PR diff.";
    }

    internal static string Counts(IReadOnlyCollection<Diagnostic> diagnostics) =>
        $"{CountLabel(diagnostics.Count, "finding")} · " +
        string.Join(" · ", Enum.GetValues<DiagnosticLevel>().Select(level => CountLabel(
            diagnostics.Count(finding => finding.Level == level), level.ToString().ToLowerInvariant())));

    internal static string CountLabel(int count, string singular) => $"{count:N0} {singular}{(count == 1 ? "" : "s")}";

    internal static bool ReachesFailureThreshold(IReadOnlyCollection<Diagnostic> diagnostics, ReviewReportContext context) =>
        context.FailOn is { } level && diagnostics.Any(finding => context.AiPolicy is null
            ? finding.Level <= level
            : finding.Origins.Any(origin => origin.Tool == "cmf-codereview" && origin.Level <= level));

    internal static string FindingPolicy(ReviewReportContext context) => context.FailOn is { } level
        ? context.AiPolicy is null
            ? $"Finding failure threshold: {level}."
            : $"Roslyn failure threshold: {level}. AI findings are advisory."
        : "Review findings are advisory.";

    internal static string DescribePolicy(OfficialAiPolicyInfo policy) =>
        $"AI policy {policy.Version}{(policy.PackageVersion is null ? "" : $" (package {policy.PackageVersion})")} · " +
        $"{policy.Model} · {policy.Region} · prompt SHA-256 {policy.PromptSha256}" +
        (policy.ProjectScope is { } scope
            ? $" · .cmf-pr-analyzer.json ({scope.Rules} rules, {scope.Source}, SHA-256 {scope.Sha256})"
            : "");

    internal static string Location(Diagnostic finding) => finding.Path is null
        ? "No file location"
        : finding.StartLine is > 0 ? $"{finding.Path}:{finding.StartLine}" : finding.Path;

    internal static bool AiOnly(Diagnostic finding) =>
        finding.Origins.Count > 0 && finding.Origins.All(origin => origin.Tool == "ai-code-review");

    internal static IEnumerable<Diagnostic> Ordered(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.OrderBy(finding => finding.Level)
            .ThenBy(finding => finding.Path, StringComparer.Ordinal)
            .ThenBy(finding => finding.StartLine)
            .ThenBy(finding => finding.RuleId, StringComparer.Ordinal);

    internal static IEnumerable<(Diagnostic Finding, int Count)> Priorities(
        IReadOnlyCollection<Diagnostic> diagnostics, bool aiOnly)
    {
        var ordered = Ordered(diagnostics.Where(finding => AiOnly(finding) == aiOnly));
        if (aiOnly)
        {
            // An AI category can describe unrelated problems. Show individual examples from distinct files.
            return ordered.DistinctBy(finding => finding.Path ?? finding.Fingerprint).Select(finding => (finding, 1));
        }

        return ordered.GroupBy(finding => (finding.Tool, finding.RuleId))
            .Select(group => (Finding: group.First(), Count: group.Count()))
            .OrderBy(item => item.Finding.Level)
            .ThenByDescending(item => item.Count)
            .ThenBy(item => item.Finding.RuleId, StringComparer.Ordinal);
    }

    private static string BuildMarkdown(IReadOnlyCollection<Diagnostic> diagnostics, IReadOnlyCollection<AnalyzerRun> runs,
        ReviewReportContext context, IReadOnlyCollection<Diagnostic>? changedLineFindings = null)
    {
        var findings = changedLineFindings ?? diagnostics;
        var builder = new StringBuilder("# CMF pull request analysis\n\n");
        if (context.Scope.Length > 0)
        {
            builder.AppendLine(Markdown(context.Scope)).AppendLine();
        }
        builder.AppendLine($"**{Markdown(Outcome(diagnostics, runs, context, changedLineFindings?.Count))}**  ");
        builder.AppendLine(Counts(findings) + "  ");
        builder.AppendLine(FindingPolicy(context)).AppendLine();
        if (context.AiPolicy is { } policy)
        {
            builder.AppendLine(Markdown(DescribePolicy(policy))).AppendLine();
        }
        if (changedLineFindings is not null)
        {
            builder.AppendLine("This summary covers verified lines in the PR diff. The full report includes findings elsewhere.").AppendLine();
        }
        if (ReviewReportContext.IsWebLink(context.ArtifactsUrl))
        {
            builder.AppendLine($"[Open build artifacts for the full HTML report and SARIF]({MarkdownUrl(context.ArtifactsUrl!)})").AppendLine();
        }
        if (runs.Count > 0)
        {
            builder.AppendLine("### Analyzer coverage").AppendLine();
            foreach (var run in runs)
            {
                builder.AppendLine($"- {Markdown(run.Describe(), 450)}");
            }
            builder.AppendLine();
        }

        AppendMarkdownPriorities(builder, Priorities(findings, aiOnly: false).Take(5), "Start here", context);
        AppendMarkdownPriorities(builder, Priorities(findings, aiOnly: true).Take(2), "AI-only suggestions to review", context);
        if (findings.Count > 0)
        {
            builder.AppendLine("Use the full HTML report to see all occurrences and filter by severity, source, rule or file.");
        }
        return builder.ToString();
    }

    private static void AppendMarkdownPriorities(StringBuilder builder, IEnumerable<(Diagnostic Finding, int Count)> priorities,
        string heading, ReviewReportContext context)
    {
        var items = priorities.ToArray();
        if (items.Length == 0)
        {
            return;
        }
        builder.AppendLine($"### {heading}").AppendLine();
        foreach (var (finding, count) in items)
        {
            var location = Markdown(Location(finding), 260);
            if (context.SourceLink(finding) is { } link)
            {
                location = $"[{location}]({MarkdownUrl(link)})";
            }
            builder.AppendLine($"- **{finding.Level} · {Markdown(finding.SourceLabel, 160)}**{OccurrenceLabel(count)} · {location}  ");
            builder.AppendLine($"  {Markdown(finding.Message, 300)}");
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
            {
                builder.AppendLine($"  - Suggestion: {Markdown(finding.Suggestion, 350)}");
            }
        }
        builder.AppendLine();
    }

    private static void AppendTerminalPriorities(StringBuilder builder, IEnumerable<(Diagnostic Finding, int Count)> priorities,
        string heading)
    {
        var items = priorities.ToArray();
        if (items.Length == 0)
        {
            return;
        }

        builder.AppendLine().AppendLine(heading);
        foreach (var (finding, count) in items)
        {
            builder.AppendLine($"  {finding.Level} · {PlainLine(finding.RuleId, 90)}{OccurrenceLabel(count)} · {PlainLine(Location(finding))}");
            builder.AppendLine($"    {PlainLine(finding.Message, 180)}");
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
            {
                builder.AppendLine($"    Try: {PlainLine(finding.Suggestion, 180)}");
            }
        }
        builder.AppendLine();
    }

    private static string OccurrenceLabel(int count) => count > 1 ? $" · {CountLabel(count, "occurrence")}" : "";

    private static string PlainLine(string value, int limit = int.MaxValue)
    {
        var line = new string(string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(character => !char.IsControl(character)).ToArray())
            .Replace("##vso[", "# #vso[", StringComparison.OrdinalIgnoreCase)
            .Replace("##[", "# #[", StringComparison.Ordinal);
        return line.Length > limit ? line[..limit] + "…" : line;
    }

    private static string Markdown(string value, int limit = int.MaxValue) => WebUtility.HtmlEncode(PlainLine(value, limit))
        .Replace("\\", "\\\\").Replace("\x60", "\\\x60").Replace("*", "\\*").Replace("_", "\\_")
        .Replace("[", "\\[").Replace("]", "\\]").Replace("@", "&#64;");

    private static string MarkdownUrl(Uri uri) => uri.AbsoluteUri.Replace("(", "%28").Replace(")", "%29");
}
