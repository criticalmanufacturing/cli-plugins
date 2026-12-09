using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class SummaryWriterTests
{
    [Fact]
    public void SerializeMarkdown_IncludesLevelsLocationAndSuggestion()
    {
        var diagnostic = new Diagnostic(
            "cmf-codereview",
            "CM001",
            "Problem",
            DiagnosticLevel.Error,
            "src/File.cs",
            12,
            null,
            "Fix it",
            "fingerprint");

        var summary = SummaryWriter.Serialize([diagnostic], SummaryFormat.Markdown);

        Assert.Contains("# CMF pull request analysis", summary);
        Assert.Contains("cmf-codereview/CM001", summary);
        Assert.Contains("src/File.cs:12", summary);
        Assert.Contains("Suggestion: Fix it", summary);
    }

    [Fact]
    public void SerializeHtml_EncodesDiagnosticContent()
    {
        var diagnostic = new Diagnostic(
            "ai-code-review",
            "ai-bug",
            "Unsafe <value> {{LOGO}}",
            DiagnosticLevel.Warning,
            "src/File.cs",
            4,
            null,
            null,
            "fingerprint");

        var summary = SummaryWriter.Serialize([diagnostic], SummaryFormat.Html);

        Assert.Contains("Unsafe &lt;value&gt;", summary);
        Assert.DoesNotContain("Unsafe <value>", summary);
        Assert.Contains("Unsafe &lt;value&gt; {{LOGO}}", summary);
        Assert.Contains("data:image/png;base64,", summary);
        Assert.Contains("id=\"filters\"", summary);
    }

    [Theory]
    [InlineData("\"Critical\"")]
    [InlineData("2")]
    public void SerializeHtml_PreservesRoslynContextAndRulesAfterMerging(string severity)
    {
        var aggregator = new DiagnosticAggregator();
        var roslyn = aggregator.ReadRoslyn($$"""
            {"Findings":[{"RelativePath":"src/Fixture.cs","LineNumber":12,"Severity":{{severity}},
              "Rule":"OrchestrationSingularInsideLoop","Description":"Per-item Orchestration call appears inside a loop body.",
              "CodeAnchor":"orchestration.TrackInMaterial(item)","Snippet":"var item = Load<Item>();",
              "MethodName":"Track<T>","ServiceEndpoint":"POST /material/track","ServiceEndpointSource":"Controller",
              "ActionGroups":["TrackIn"],"CrossReference":{"Kind":"CalledByDee","Method":"BeforeTrack","ExtraCount":2},
              "LoopExposure":{"LoopMethod":"Process","LoopLocation":"src/Service.cs:10","Path":[
                {"CallerMethodName":"Process","CallerRelativePath":"src/Service.cs","CallerLine":10}]},
              "Escalation":{"BaseSeverity":1,"Reasons":["NestedLoop","CalledFromLoopElsewhere"],"NestedLoopDepth":2}
            }]}
            """, "/repo");
        var ai = aggregator.ReadAiReview("""
            {"comments":[{"file":"src/Fixture.cs","line":12,"type":"performance",
              "comment":"Calling `orchestration.TrackInMaterial(item)` inside the loop makes one orchestration call per item."}]}
            """, "/repo");
        var findings = aggregator.Merge(roslyn, ai);

        var finding = Assert.Single(findings);
        Assert.Equal(DiagnosticLevel.Error, finding.Level);
        Assert.Equal(2, finding.Origins.Count);

        var localHtml = SummaryWriter.Serialize(findings, SummaryFormat.Html);
        var prHtml = SummaryWriter.Serialize(findings, SummaryFormat.Html, context: new ReviewReportContext("120954"));

        Assert.Contains("Roslyn original severity <strong>Critical</strong>", prHtml);
        Assert.Contains("<details class=\"roslyn-context\"><summary>Roslyn context</summary>", prHtml);
        Assert.Contains("<dt>Method</dt><dd>Track&lt;T&gt;</dd>", prHtml);
        Assert.Contains("POST /material/track", prHtml);
        Assert.Contains("<dt>Action Groups</dt><dd>TrackIn</dd>", prHtml);
        Assert.Contains("Called by a DEE", prHtml);
        Assert.Contains("BeforeTrack", prHtml);
        Assert.Contains("<dt>Call chain</dt><dd><ol>", prHtml);
        Assert.Contains("src/Service.cs:10", prHtml);
        Assert.Contains("<dt>Base severity</dt><dd>High</dd>", prHtml);
        Assert.Contains("Nested loop, Called from a loop elsewhere", prHtml);
        Assert.Contains("nesting depth 2", prHtml);
        Assert.Contains("data-rules=\"[&quot;OrchestrationSingularInsideLoop&quot;,&quot;ai-performance&quot;]\"", prHtml);
        Assert.Contains("<option value=\"OrchestrationSingularInsideLoop\">OrchestrationSingularInsideLoop</option>", prHtml);
        Assert.Contains("<option value=\"ai-performance\">ai-performance</option>", prHtml);
        Assert.Contains("<code>var item = Load&lt;Item&gt;();</code>", localHtml);
        Assert.DoesNotContain("var item = Load", prHtml);
    }

    [Fact]
    public void SummaryKeepsCoverageAndPrioritiesWithoutDumpingEveryOccurrence()
    {
        var first = new Diagnostic("cmf-codereview", "Loop", "Query in loop", DiagnosticLevel.Error,
            "src/A.cs", 4, 1, "Move the query", "static");
        var duplicateRule = first with { Path = "src/Z.cs" };
        var ai = new Diagnostic("ai-code-review", "ai-logic", "AI signal", DiagnosticLevel.Warning,
            "src/B.cs", 6, 1, null, "ai");
        var merged = first with { Origins = [..first.Origins, ..ai.Origins] };
        AnalyzerRun[] runs =
        [
            new("cmf-codereview", AnalyzerRunStatus.Complete, []),
            new("ai-code-review", AnalyzerRunStatus.Partial, [], "Timed out", new AnalyzerCoverage(3, 5, 5, 3))
        ];
        var context = new ReviewReportContext("68", "abc", 3, new Uri("https://example.test/team/_git/repo"),
            new Uri("https://example.test/team/_build/results?view=artifacts"), DiagnosticLevel.Error);
        Diagnostic[] findings = [merged, duplicateRule, ai];

        var markdown = SummaryWriter.Serialize(findings, SummaryFormat.Markdown, runs, context);
        var terminal = SummaryWriter.SerializeTerminal(findings, runs, context, "results.html", "results.sarif");
        var html = SummaryWriter.Serialize(findings, SummaryFormat.Html, runs, context);

        Assert.Contains("Analysis is incomplete", markdown);
        Assert.Contains("failure threshold (Error)", markdown);
        Assert.Contains("3/5 changed files reviewed", markdown);
        Assert.Contains("2 occurrences", markdown);
        Assert.Contains("cmf-codereview/Loop, ai-code-review/ai-logic", markdown);
        Assert.DoesNotContain("src/Z.cs", markdown);
        Assert.Contains("AI-only suggestions to review", markdown);
        Assert.Contains("view=artifacts", markdown);
        Assert.Contains("version=GCabc", markdown);
        Assert.Contains("Try: Move the query", terminal);
        Assert.Contains("HTML report: results.html", terminal);
        Assert.Contains("src/Z.cs", Uri.UnescapeDataString(html));
        Assert.Contains("data-sources=\"[&quot;cmf-codereview&quot;,&quot;ai-code-review&quot;]\"", html);
    }
}
