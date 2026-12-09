using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Serialization;

internal static class HtmlSummaryWriter
{
    private static readonly Regex Placeholder = new(@"\{\{([A-Z]+)\}\}", RegexOptions.CultureInvariant);
    private static readonly Lazy<string> Template = new(() =>
    {
        using var reader = new StreamReader(OpenResource("ReviewReport.html"));
        return reader.ReadToEnd();
    });
    private static readonly Lazy<string> Logo = new(() =>
    {
        using var resource = OpenResource("cmf-mark.png");
        using var bytes = new MemoryStream();
        resource.CopyTo(bytes);
        return Convert.ToBase64String(bytes.ToArray());
    });

    internal static string Serialize(IReadOnlyCollection<Diagnostic> diagnostics, IReadOnlyCollection<AnalyzerRun> runs,
        ReviewReportContext context)
    {
        var tools = diagnostics.SelectMany(finding => finding.Origins).Select(origin => origin.Tool)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var rules = diagnostics.SelectMany(RuleIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LOGO"] = Logo.Value,
            ["SCOPE"] = context.Scope.Length > 0 ? $"<p class=\"scope\">{Encode(context.Scope)}</p>" : "",
            ["OUTCOME"] = Encode(SummaryWriter.Outcome(diagnostics, runs, context)),
            ["POLICY"] = Encode(SummaryWriter.FindingPolicy(context)),
            ["AIPOLICY"] = context.AiPolicy is { } policy
                ? $"<p class=\"policy\">{Encode(SummaryWriter.DescribePolicy(policy))}</p>"
                : "",
            ["TOTAL"] = diagnostics.Count.ToString("N0"),
            ["ERRORS"] = Count(diagnostics, DiagnosticLevel.Error),
            ["WARNINGS"] = Count(diagnostics, DiagnosticLevel.Warning),
            ["NOTES"] = Count(diagnostics, DiagnosticLevel.Note),
            ["RUNS"] = BuildRuns(runs),
            ["PRIORITIES"] = BuildPriorities(diagnostics, context),
            ["SOURCES"] = string.Concat(tools.Select(tool =>
                $"<option value=\"{Encode(tool)}\">{Encode(ToolLabel(tool))}</option>")),
            ["RULES"] = string.Concat(rules.Select(rule =>
                $"<option value=\"{Encode(rule)}\">{Encode(rule)}</option>")),
            ["FINDINGS"] = BuildFindings(diagnostics, context),
            ["COUNT"] = diagnostics.Count == 0 ? "No findings reported." : $"{diagnostics.Count:N0} of {diagnostics.Count:N0} findings"
        };
        return Placeholder.Replace(Template.Value, token => values[token.Groups[1].Value]);
    }

    private static string BuildRuns(IReadOnlyCollection<AnalyzerRun> runs)
    {
        if (runs.Count == 0)
        {
            return "";
        }

        var html = new StringBuilder("<section aria-labelledby=\"coverage\"><h2 id=\"coverage\">Analyzer coverage</h2><ul class=\"coverage\">");
        foreach (var run in runs)
        {
            html.Append($"<li><div class=\"coverage-title\"><strong>{Encode(ToolLabel(run.Tool))}</strong>");
            html.Append($"<span class=\"status {run.Status}\">{run.Status}</span></div>");
            if (run.Coverage is { } coverage)
            {
                html.Append($"<p>{coverage.ReviewedFiles:N0} / {coverage.ChangedFiles:N0} changed files reviewed");
                if (coverage.SubmittedFiles is int submitted)
                {
                    html.Append($" · {submitted:N0} submitted in full");
                }
                html.Append($" · {coverage.ReviewableFiles:N0} reviewable");
                if (coverage.ExcludedFiles is > 0)
                {
                    html.Append($" · {coverage.ExcludedFiles:N0} excluded");
                }
                if (coverage.FilesWithoutAdditions is > 0)
                {
                    html.Append($" · {coverage.FilesWithoutAdditions:N0} without additions");
                }
                html.Append($" · iteration {coverage.Iteration}</p>");
            }
            if (!string.IsNullOrWhiteSpace(run.Message))
            {
                html.Append($"<p>{Encode(run.Message)}</p>");
            }
            html.Append("</li>");
        }
        return html.Append("</ul></section>").ToString();
    }

    private static string BuildPriorities(IReadOnlyCollection<Diagnostic> diagnostics, ReviewReportContext context)
    {
        if (diagnostics.Count == 0)
        {
            return "";
        }

        var html = new StringBuilder("<section aria-labelledby=\"priorities\"><h2 id=\"priorities\">Start here</h2><div class=\"priority-grid\">");
        foreach (var (finding, count) in SummaryWriter.Priorities(diagnostics, aiOnly: false).Take(3)
            .Concat(SummaryWriter.Priorities(diagnostics, aiOnly: true).Take(1)))
        {
            var label = SummaryWriter.AiOnly(finding) ? "AI only" : SummaryWriter.CountLabel(count, "occurrence");
            html.Append($"<article class=\"priority\"><div class=\"priority-meta\"><span class=\"severity {finding.Level}\">{finding.Level}</span>");
            html.Append($"<span>{label}</span></div>");
            html.Append($"<h3>{Encode(finding.RuleId)}</h3><p>{Encode(finding.Message)}</p>");
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
            {
                html.Append($"<p><strong>Try:</strong> {Encode(finding.Suggestion)}</p>");
            }
            html.Append($"<div class=\"location\">{BuildLocation(finding, context, compact: true)}</div></article>");
        }
        return html.Append("</div></section>").ToString();
    }

    private static string BuildFindings(IReadOnlyCollection<Diagnostic> diagnostics, ReviewReportContext context)
    {
        var html = new StringBuilder();
        foreach (var finding in SummaryWriter.Ordered(diagnostics))
        {
            var tools = JsonSerializer.Serialize(finding.Origins.Select(origin => origin.Tool).Distinct(StringComparer.Ordinal));
            var rules = JsonSerializer.Serialize(RuleIds(finding));
            html.Append($"<li class=\"finding\" data-level=\"{finding.Level}\" data-sources=\"{Encode(tools)}\" data-rules=\"{Encode(rules)}\">");
            html.Append($"<div class=\"finding-main\"><span class=\"severity {finding.Level}\">{finding.Level}</span><div>");
            html.Append($"<h3>{Encode(finding.RuleId)}</h3><div class=\"location\">{BuildLocation(finding, context)}</div></div></div>");
            var roslynContexts = finding.Origins.Select(origin => origin.RoslynContext).OfType<RoslynFindingContext>().ToArray();
            var roslynSeverities = roslynContexts.Select(roslyn => roslyn.Severity)
                .Where(severity => !string.IsNullOrWhiteSpace(severity)).Distinct(StringComparer.Ordinal).ToArray();
            if (roslynSeverities.Length > 0)
            {
                html.Append($"<p class=\"roslyn-severity\">Roslyn original severity <strong>{Encode(string.Join(", ", roslynSeverities))}</strong></p>");
            }
            html.Append($"<p>{Encode(finding.Message)}</p>");
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
            {
                html.Append($"<p class=\"suggestion\"><strong>Suggestion</strong> {Encode(finding.Suggestion)}</p>");
            }
            html.Append($"<details><summary>{Encode(string.Join(" · ", finding.Origins.Select(origin => ToolLabel(origin.Tool)).Distinct()))}</summary><ul>");
            foreach (var origin in finding.Origins)
            {
                html.Append($"<li><strong>{Encode(ToolLabel(origin.Tool))} / {Encode(origin.RuleId)}</strong> · {origin.Level}");
                if (origin.StartLine is int line)
                {
                    html.Append($" · line {line}");
                }
                html.Append($"<p>{Encode(origin.Message)}</p>");
                if (!string.IsNullOrWhiteSpace(origin.Suggestion))
                {
                    html.Append($"<p><strong>Suggestion</strong> {Encode(origin.Suggestion)}</p>");
                }
                html.Append("</li>");
            }
            html.Append("</ul></details>");
            foreach (var roslyn in roslynContexts)
            {
                AppendRoslynContext(html, roslyn, includeSnippet: string.IsNullOrWhiteSpace(context.PullRequestId));
            }
            html.Append("</li>");
        }
        return html.ToString();
    }

    private static IEnumerable<string> RuleIds(Diagnostic finding) =>
        finding.Origins.Select(origin => origin.RuleId).Prepend(finding.RuleId)
            .Where(rule => !string.IsNullOrWhiteSpace(rule)).Distinct(StringComparer.Ordinal);

    private static void AppendRoslynContext(StringBuilder html, RoslynFindingContext roslyn, bool includeSnippet)
    {
        var fields = new StringBuilder();
        AppendContextField(fields, "Method", roslyn.Method);
        AppendContextField(fields, "Possible service endpoint", JoinContext(roslyn.Endpoint, roslyn.EndpointSource));
        AppendContextField(fields, "Action Groups", string.Join(", ", roslyn.ActionGroups));
        if (roslyn.CrossReference is { } reference)
        {
            var relation = reference.Kind switch
            {
                "CalledByOrchestration" => "Called by orchestration",
                "CalledByDee" => "Called by a DEE",
                "NoCallerFound" => "No caller found by the static scan",
                _ => reference.Kind
            };
            AppendContextField(fields, "Cross-reference", JoinContext(relation, reference.Method, reference.Location,
                reference.Endpoint, reference.ExtraCount is int count ? $"+{count} more" : null));
        }
        if (roslyn.LoopExposure is { } loop)
        {
            AppendContextField(fields, "Caller-side loop", JoinContext(loop.Method, loop.Location));
            if (loop.CallChain.Count > 0)
            {
                fields.Append("<dt>Call chain</dt><dd><ol>");
                foreach (var call in loop.CallChain)
                {
                    fields.Append($"<li>{Encode(call)}</li>");
                }
                fields.Append("</ol></dd>");
            }
        }
        if (roslyn.Escalation is { } escalation)
        {
            AppendContextField(fields, "Base severity", escalation.BaseSeverity);
            var reasons = escalation.Reasons.Select(reason => reason switch
            {
                "NestedLoop" => "Nested loop",
                "CalledFromLoopElsewhere" => "Called from a loop elsewhere",
                _ => reason
            });
            AppendContextField(fields, "Escalation", JoinContext(string.Join(", ", reasons),
                escalation.NestedLoopDepth is int depth ? $"nesting depth {depth}" : null));
        }

        // The native snippet can contain project literals. Only include it in a local report.
        var showSnippet = includeSnippet && !string.IsNullOrWhiteSpace(roslyn.Snippet);
        if (fields.Length == 0 && !showSnippet)
        {
            return;
        }
        html.Append("<details class=\"roslyn-context\"><summary>Roslyn context</summary>");
        if (fields.Length > 0)
        {
            html.Append("<dl>").Append(fields).Append("</dl>");
        }
        if (showSnippet)
        {
            html.Append($"<pre><code>{Encode(roslyn.Snippet!)}</code></pre>");
        }
        html.Append("</details>");
    }

    private static void AppendContextField(StringBuilder html, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            html.Append($"<dt>{label}</dt><dd>{Encode(value)}</dd>");
        }
    }

    private static string JoinContext(params string?[] values) =>
        string.Join(" · ", values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string BuildLocation(Diagnostic finding, ReviewReportContext context, bool compact = false)
    {
        var location = Encode(SummaryWriter.Location(finding));
        var slash = compact ? location.LastIndexOf('/') : -1;
        var label = slash >= 0 ? location[(slash + 1)..] : location;
        var title = slash >= 0 ? $" title=\"{location}\"" : "";
        return context.SourceLink(finding) is { } link
            ? $"<a href=\"{Encode(link.AbsoluteUri)}\"{title}>{label}</a>"
            : $"<span{title}>{label}</span>";
    }

    private static string ToolLabel(string tool) => tool switch
    {
        "cmf-codereview" => "Roslyn · cmf-codereview",
        "ai-code-review" => "AI · ai-code-review",
        _ => tool
    };

    private static string Count(IReadOnlyCollection<Diagnostic> diagnostics, DiagnosticLevel level) =>
        diagnostics.Count(finding => finding.Level == level).ToString("N0");

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static Stream OpenResource(string name) =>
        typeof(HtmlSummaryWriter).Assembly.GetManifestResourceStream($"Cmf.Cli.Plugin.PrAnalyzer.Resources.{name}")
        ?? throw new InvalidOperationException($"Missing report resource: {name}");
}
