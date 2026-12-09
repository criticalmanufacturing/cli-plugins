using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class DiagnosticAggregatorTests
{
    [Theory]
    [InlineData("`entry.Load(levelsToLoad: 3)` loads three relation levels, so every load also pulls large related object graphs. The cost is multiplied for each entry in the loop.", "Load with levelsToLoad 1 or lower.", null, true)]
    [InlineData("`entry.Load(levelsToLoad: 3)` loads three levels of relations for every entry. This greatly increases the data fetched, even though the loop only uses `entry.Id`.", "Use the default single-level load.", null, true)]
    [InlineData("`entry.Load(levelsToLoad: 3)` uses a load depth greater than one.", null, "load-depth", true)]
    [InlineData("`entry.Load(levelsToLoad: 3)` uses a load depth greater than one.", null, "load-in-loop", false)]
    [InlineData("`entry.Load(levelsToLoad: 3)` loads three relation levels.", "Load all entries outside the loop.", null, false)]
    [InlineData("`entry.Load(levelsToLoad: 3)` loads two relation levels.", "Use the default single-level load.", null, false)]
    [InlineData("`other.Load(levelsToLoad: 3)` uses a load depth greater than one.", null, null, false)]
    public void Merge_KeepsDepthAndLoopFindingsSeparateOnTheSameInvocation(
        string depthMessage, string? depthSuggestion, string? referenceKind, bool mergesDepth)
    {
        var aggregator = new DiagnosticAggregator();
        var roslyn = aggregator.ReadRoslyn("""
            [
              {"RelativePath":"Cases.cs","LineNumber":15,"Rule":"LevelsToLoadGreaterThanOne","Severity":"Critical",
               "Description":"Load uses levelsToLoad 3.","Snippet":"entry.Load(levelsToLoad: 3);"},
              {"RelativePath":"Cases.cs","LineNumber":15,"Rule":"LoadInsideLoop","Severity":"High",
               "Description":"Load appears inside a loop.","Snippet":"entry.Load(levelsToLoad: 3);"}
            ]
            """, "/repo");
        var target = roslyn.Single(finding => finding.RuleId ==
            (referenceKind == "load-in-loop" ? "LoadInsideLoop" : "LevelsToLoadGreaterThanOne"));
        var review = System.Text.Json.JsonSerializer.Serialize(new
        {
            comments = new[]
            {
                new { file = "Cases.cs", line = 15, type = "performance", comment = depthMessage,
                    suggestion = depthSuggestion, roslynId = referenceKind is null ? null : target.Fingerprint, roslynKind = referenceKind },
                new { file = "Cases.cs", line = 15, type = "performance", comment = "Calling `entry.Load(levelsToLoad: 3)` inside the loop.",
                    suggestion = (string?)"Load the collection once before the loop.", roslynId = (string?)null, roslynKind = (string?)null }
            }
        });

        var findings = aggregator.Merge(roslyn, aggregator.ReadAiReview(review, "/repo"));

        Assert.Equal(mergesDepth ? 2 : 3, findings.Count);
        var depth = Assert.Single(findings, finding => finding.RuleId == "LevelsToLoadGreaterThanOne");
        Assert.Equal(mergesDepth ? 2 : 1, depth.Origins.Count);
        if (mergesDepth)
        {
            Assert.Equal(depthMessage, depth.Origins[1].Message);
        }
        var loop = Assert.Single(findings, finding => finding.RuleId == "LoadInsideLoop");
        Assert.Equal(2, loop.Origins.Count);
        Assert.Equal("Calling `entry.Load(levelsToLoad: 3)` inside the loop.", loop.Origins[1].Message);
    }

    [Theory]
    [InlineData("DirectEntityInstantiation", "return new Material(default!, default!);", "bug", "Directly instantiating `new Material(default!, default!)` bypasses the entity factory.", true)]
    [InlineData("LoadReferenceForFkOnly", "return material.Product.Id;", "performance", "`material.Product.Id` lazily loads the full Product entity only to read its foreign key id.", true)]
    [InlineData("LoadReferenceForFkOnly", "return material.Product.Id;", "performance", "`material.Product.Id` throws when the Product is null.", false)]
    [InlineData("LoadReferenceForFkOnly", "return Verify(material.Product.Id, other.Product.Id);", "performance", "`material.Product.Id` lazily loads the full Product entity only to read its foreign key id.", false)]
    public void Merge_UsesExactOperationForMedicalReturnStatement(string rule, string snippet, string kind, string message, bool merged)
    {
        var aggregator = new DiagnosticAggregator();
        var roslyn = aggregator.ReadRoslyn($$"""
            [{"RelativePath":"Cases.cs","LineNumber":15,"Rule":"{{rule}}","Severity":"High","Description":"Static finding","Snippet":"{{snippet}}"}]
            """, "/repo");
        var ai = aggregator.ReadAiReview($$"""
            {"comments":[{"file":"Cases.cs","line":15,"type":"{{kind}}","comment":"{{message}}"}]}
            """, "/repo");

        var findings = aggregator.Merge(roslyn, ai);

        Assert.Equal(merged ? 1 : 2, findings.Count);
        Assert.Equal(merged ? 2 : 1, findings.Single(finding => finding.RuleId == rule).Origins.Count);
    }

    [Theory]
    [InlineData("[\"reviewed.cs\"]", 1, true)]
    [InlineData("[\"reviewed.cs\"]", 0, false)]
    [InlineData("[]", 1, false)]
    public void ReadAiOutput_RequiresVerifiedAccountingForExcludedAndRemovedFiles(string paths, int excluded, bool complete)
    {
        var output = $$"""
            {"schemaVersion":1,"tool":"ai-code-review","status":"complete","complete":true,"comments":[],
             "coverage":{"iteration":3,"changedFiles":3,"reviewableFiles":1,"submittedFiles":1,"reviewedFiles":1,
                         "reviewedPaths":{{paths}},"excludedFiles":{{excluded}},"filesWithoutAdditions":1}
            }
            """;
        var (_, warning, _) = new DiagnosticAggregator().ReadAiReviewCliOutput(output, "/repo", requireVerifiedCoverage: true);

        Assert.Equal(complete, warning is null);
    }
    [Fact]
    public void ActionableReviewKeepsIndependentSecurityFindingsAndReconcilesVerifiedAlerts()
    {
        const string review = """
            {"schemaVersion":1,"tool":"ai-code-review","status":"complete",
             "redactions":[{"file":"settings","line":24}],
             "unpinnedDependencies":[{"file":"mcp.json","line":10,"package":"@scope/tool@latest-cm"}],
             "comments":[
               {"file":"settings","line":24,"type":"style","comment":"Rename this setting."},
               {"file":"/settings","line":24,"type":"security","comment":"The admin password is added with a literal value."},
               {"file":"settings","line":24,"type":"security","comment":"The password reset skips the authorization check."},
               {"file":"settings","line":24,"type":"security","comment":"The request logs the password in plain text."},
               {"file":"settings","line":25,"type":"security","comment":"A token value is committed to source control."},
               {"file":"mcp.json","line":10,"type":"security","comment":"The floating tag for @scope/tool runs unverified code."},
               {"file":"mcp.json","line":10,"type":"security","comment":"The floating tag for @scope/tool-other runs unverified code."}
             ]}
            """;

        var (findings, warning, _) = new DiagnosticAggregator().ReadAiReviewCliOutput(
            review, "/repo", requireVerifiedCoverage: true, actionableFindingsOnly: true);

        Assert.Null(warning);
        Assert.Equal(6, findings.Count);
        Assert.Single(findings, finding => finding.RuleId == "secret-redacted" && finding.StartLine == 24);
        Assert.Single(findings, finding => finding.RuleId == "unpinned-executable-dependency" &&
            finding.Message.Contains("@scope/tool@latest-cm", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Message.Contains("authorization", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Message.Contains("logs the password", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.StartLine == 25);
        Assert.Contains(findings, finding => finding.Message.Contains("@scope/tool-other", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadAiOutput_ReportsSecretLocationsSeparatelyFromModelFindings()
    {
        const string output = """
            {"schemaVersion":1,"tool":"ai-code-review","status":"complete","comments":[],
             "redactions":[{"file":"tests/integration.runsettings","line":24}]}
            """;

        var (findings, message, _) = new DiagnosticAggregator().ReadAiReviewCliOutput(output, "/repo", true);
        var finding = Assert.Single(findings);
        Assert.Equal("secret-redacted", finding.RuleId);
        Assert.Equal("cmf-secret-redaction", finding.Tool);
        Assert.Equal("tests/integration.runsettings", finding.Path);
        Assert.Equal(24, finding.StartLine);
        Assert.Equal(DiagnosticLevel.Error, finding.Level);
        Assert.Null(message);
    }

    [Theory]
    [InlineData("A new query object is built and executed for every version. Also move `oldUIPage.Load()` out of the loop.", false, 3)]
    [InlineData("The query object allocates memory every iteration.", false, 4)]
    [InlineData("A new query object is built and executed for every version.", true, 5)]
    public void Merge_UsesVerifiedQueryCreationOnlyForAnUnambiguousRepeatedExecution(string suggestion, bool ambiguous, int count)
    {
        var extra = ambiguous ? "," + QueryFinding(108, "otherQuery.Execute(false, null)") : "";
        var roslyn = $$"""
            {"schemaVersion":1,"tool":"cmf-codereview","status":"complete","findings":[
                {{QueryFinding(106, "query.Execute(false, null)")}}{{extra}},
                {"RelativePath":"UIPageUtilities.cs","LineNumber":110,"CodeAnchor":"uiPageToTerminate.Load()","Severity":"High","Rule":"LoadInsideLoop","Description":"Load"},
                {"RelativePath":"UIPageUtilities.cs","LineNumber":119,"CodeAnchor":"oldUIPage.Load()","Severity":"High","Rule":"LoadInsideLoop","Description":"Load"}
            ]}
            """;
        var ai = System.Text.Json.JsonSerializer.Serialize(new
        {
            comments = new[] { new { file = "UIPageUtilities.cs", line = 29, type = "performance",
                comment = "Calling `_entityFactory.Create<IQueryObject>()` inside the loop.", suggestion } }
        });
        var aggregator = new DiagnosticAggregator();
        var findings = aggregator.Merge(aggregator.ReadRoslyn(roslyn, "/repo"), aggregator.ReadAiReview(ai, "/repo"));

        Assert.Equal(count, findings.Count);
        Assert.All(findings.Where(finding => finding.RuleId == "LoadInsideLoop"), finding => Assert.Single(finding.Origins));
        if (count == 3)
        {
            var execution = Assert.Single(findings, finding => finding.RuleId == "QueryExecuteInsideLoop");
            Assert.Equal(106, execution.StartLine);
            Assert.Equal(new int?[] { 106, 29 }, execution.Origins.Select(origin => origin.StartLine));
            Assert.Equal(suggestion, execution.Origins[1].Suggestion);
        }

        static string QueryFinding(int line, string expression) => $$"""
            {"RelativePath":"UIPageUtilities.cs","LineNumber":{{line}},"CodeAnchor":"{{expression}}","Severity":"High",
                "Rule":"QueryExecuteInsideLoop","Description":"Query execution",
                "QueryCreation":{"Line":29,"CodeAnchor":"_entityFactory.Create<IQueryObject>()"}
            }
            """;
    }

    [Fact]
    public void ReadAiReviewCliOutput_UsesStructuredTruncationStatus()
    {
        const string output = """
            Reviewing
            {"schemaVersion":1,"tool":"ai-code-review","status":"partial","warnings":["truncated-diff"],"comments":[]}
            Done
            """;

        var (_, message, _) = new DiagnosticAggregator().ReadAiReviewCliOutput(output, "/repo", requireVerifiedCoverage: true);

        Assert.Equal("The AI CLI truncated the diff.", message);
    }

    [Fact]
    public void ReadAiOutput_RetainsConfirmedFindingsAndCoverageAfterBundleFailure()
    {
        const string output = """
            {"schemaVersion":1,"tool":"ai-code-review","status":"failed","warnings":["bundle-execution-failed"],
             "coverage":{"iteration":1,"changedFiles":2,"reviewableFiles":2,"submittedFiles":1,"reviewedFiles":1},
             "comments":[{"file":"One.cs","line":2,"type":"bug","comment":"A reviewed issue"}]}
            """;

        var (findings, message, coverage) = new DiagnosticAggregator().ReadAiReviewCliOutput(output, "/repo", true);

        Assert.Contains("Findings from successful bundles are included.", message);
        Assert.Single(findings);
        Assert.Equal(1, coverage?.ReviewedFiles);
    }

    [Fact]
    public void VersionedReaders_RejectUnsupportedVersions()
    {
        Assert.Throws<FormatException>(() => new DiagnosticAggregator().ReadRoslyn(
            """{"schemaVersion":2,"tool":"cmf-codereview","status":"complete","findings":[]}""", "/repo"));
        Assert.Throws<FormatException>(() => new DiagnosticAggregator().ReadAiReviewCliOutput(
            """{"schemaVersion":2,"tool":"ai-code-review","status":"complete","comments":[]}""", "/repo"));
    }

    [Theory]
    [InlineData(0, DiagnosticLevel.Warning)]
    [InlineData(1, DiagnosticLevel.Error)]
    [InlineData(2, DiagnosticLevel.Error)]
    public void ReadRoslyn_AcceptsLegacyNumericSeverity(int severity, DiagnosticLevel expected)
    {
        var findings = new DiagnosticAggregator().ReadRoslyn(
            $$"""[{"Severity":{{severity}},"Rule":"CM001","Description":"Problem"}]""", "/repo");

        Assert.Equal(expected, Assert.Single(findings).Level);
    }

    [Fact]
    public void Merge_DeduplicatesDiagnosticsByFingerprint()
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = "[{\"RelativePath\":\"src\\\u002FFile.cs\",\"LineNumber\":12,\"Severity\":\"High\",\"Rule\":\"CM001\",\"Description\":\"Problem\",\"SuggestedFix\":\"Fix\"}]";
        const string ai = "{\"comments\":[{\"file\":\"src/File.cs\",\"line\":12,\"type\":\"bug\",\"comment\":\"Problem\",\"suggestion\":\"Fix\"}]}";

        var findings = aggregator.Merge(
            aggregator.ReadRoslyn(roslyn, "C:\\repo"),
            aggregator.ReadAiReview(ai, "C:\\repo"));

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, finding => finding.Tool == "cmf-codereview");
        Assert.Contains(findings, finding => finding.Tool == "ai-code-review");
    }

    [Theory]
    [InlineData("Calling `item.Load()` inside the loop.")]
    [InlineData("[P2] Calling `item.Load();` inside the loop.")]
    public void Merge_CombinesMatchingFindingsAndRetainsBothSources(string comment)
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = """
            [{"RelativePath":"src/File.cs","LineNumber":12,"ColumnNumber":5,"CodeAnchor":"item.Load()",
              "Severity":"High","Rule":"LoadInsideLoop","Description":"Load-style call appears inside a loop body.",
              "SuggestedFix":"Use collection Load."}]
            """;
        var ai = System.Text.Json.JsonSerializer.Serialize(new
        {
            comments = new[]
            {
                new { file = "/src/File.cs", line = 12, type = "performance", comment, suggestion = "Batch loads to avoid per-item I/O." }
            }
        });
        var staticFindings = aggregator.ReadRoslyn(roslyn, "/repo");
        var aiFindings = aggregator.ReadAiReview(ai, "/repo");

        var finding = Assert.Single(aggregator.Merge(aiFindings, staticFindings, aiFindings, staticFindings));
        Assert.Equal("LoadInsideLoop", finding.RuleId);
        Assert.Equal(5, finding.StartColumn);
        Assert.Equal(staticFindings[0].Fingerprint, finding.Fingerprint);
        Assert.Equal(new[] { "cmf-codereview", "ai-code-review" }, finding.Origins.Select(origin => origin.Tool));
        Assert.Equal("Batch loads to avoid per-item I/O.", finding.Origins[1].Suggestion);

        using var report = System.Text.Json.JsonDocument.Parse(SarifWriter.Serialize([finding]));
        var origins = report.RootElement.GetProperty("runs")[0].GetProperty("results")[0]
            .GetProperty("properties").GetProperty("origins");
        Assert.Equal(2, origins.GetArrayLength());
        Assert.Equal("item.Load()", origins[0].GetProperty("codeAnchor").GetString());
        Assert.Equal("ai-performance", origins[1].GetProperty("ruleId").GetString());
        var summary = SummaryWriter.Serialize([finding], SummaryFormat.Markdown);
        Assert.Contains("cmf-codereview/LoadInsideLoop, ai-code-review/ai-performance", summary);
    }

    [Fact]
    public void Merge_CombinesTrackInMaterialFindingFromMedicalPilot()
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = """
            [{"RelativePath":"ReviewPilotFixture.cs","LineNumber":12,"ColumnNumber":13,
              "CodeAnchor":"materialOrchestration.TrackInMaterial(item)","Severity":"High",
              "Rule":"OrchestrationSingularInsideLoop","Description":"Per-item Orchestration call appears inside a loop body."}]
            """;
        const string ai = """
            {"comments":[
              {"file":"ReviewPilotFixture.cs","line":12,"type":"performance",
               "comment":"Calling `materialOrchestration.TrackInMaterial(item)` inside the loop makes one orchestration call per item. The interface already exposes `TrackInMaterials(IReadOnlyList<int>)` for the batch case. Each call is a separate track-in, so latency and transaction count grow linearly with `items`, and a failure partway leaves earlier items tracked in."},
              {"file":"ReviewPilotFixture.cs","line":12,"type":"performance",
               "comment":"`materialOrchestration.TrackInMaterial(item)` copies a large payload before sending it."},
              {"file":"ReviewPilotFixture.cs","line":12,"type":"bug",
               "comment":"`materialOrchestration.TrackInMaterial(item)` can dereference a null receiver."},
              {"file":"ReviewPilotFixture.cs","line":12,"type":"performance",
               "comment":"Calling `otherOrchestration.TrackInMaterial(item)` inside the loop makes one orchestration call per item."}
            ]}
            """;

        var findings = aggregator.Merge(aggregator.ReadRoslyn(roslyn, "/repo"), aggregator.ReadAiReview(ai, "/repo"));

        Assert.Equal(4, findings.Count);
        var merged = Assert.Single(findings, finding => finding.RuleId == "OrchestrationSingularInsideLoop");
        Assert.Equal(new[] { "cmf-codereview", "ai-code-review" }, merged.Origins.Select(origin => origin.Tool));
        Assert.Equal(13, merged.StartColumn);
        Assert.Contains("latency and transaction count", merged.Origins[1].Message);
    }

    [Fact]
    public void Merge_UsesTheOfficialScannerSnippetForOneOrchestrationCall()
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = """
            [{"RelativePath":"ReviewPilotFixture.cs","LineNumber":12,
              "Snippet":"materialOrchestration.TrackInMaterial(item);","Severity":2,
              "Rule":"OrchestrationSingularInsideLoop","Description":"Per-item Orchestration call appears inside a loop body."}]
            """;
        const string ai = """
            {"comments":[{"file":"ReviewPilotFixture.cs","line":12,"type":"performance",
              "comment":"Calling `materialOrchestration.TrackInMaterial(item)` inside the loop."}]}
            """;

        var finding = Assert.Single(aggregator.Merge(aggregator.ReadRoslyn(roslyn, "/repo"),
            aggregator.ReadAiReview(ai, "/repo")));

        Assert.Equal("OrchestrationSingularInsideLoop", finding.RuleId);
        Assert.Equal("materialOrchestration.TrackInMaterial(item)", finding.CodeAnchor);
        Assert.Null(finding.StartColumn);
        Assert.Equal(new[] { "cmf-codereview", "ai-code-review" }, finding.Origins.Select(origin => origin.Tool));
    }

    [Theory]
    [InlineData("DataSet dataSet = query.Execute(false, null);", true)]
    [InlineData("global::System.Data.DataSet? dataSet = query.Execute(false, null);", true)]
    [InlineData("var dataSet = query.Execute(false, null);", true)]
    [InlineData("DataSet dataSet = query.Execute(false, null); other.Load();", false)]
    [InlineData("DataSet dataSet = other.Execute(false, null);", false)]
    public void Merge_MatchesAnUnambiguousQueryInitializerAndKeepsTheLoadsSeparate(string snippet, bool matches)
    {
        var aggregator = new DiagnosticAggregator();
        var roslyn = aggregator.ReadRoslyn($$"""
            {"Findings":[
              {"RelativePath":"UIPageUtilities.cs","LineNumber":106,"Severity":"High",
               "Rule":"QueryExecuteInsideLoop","Description":"Query execution appears inside a loop body.","Snippet":"{{snippet}}"},
              {"RelativePath":"UIPageUtilities.cs","LineNumber":110,"Severity":"High",
               "Rule":"LoadInsideLoop","Description":"Load inside a loop.","Snippet":"uiPageToTerminate.Load();"},
              {"RelativePath":"UIPageUtilities.cs","LineNumber":119,"Severity":"High",
               "Rule":"LoadInsideLoop","Description":"Load inside a loop.","Snippet":"oldUIPage.Load();"}
            ]}
            """, "/repo");
        var ai = aggregator.ReadAiReview("""
            {"comments":[
              {"file":"UIPageUtilities.cs","line":106,"type":"performance",
               "comment":"Calling `query.Execute(false, null)` inside the loop."}
            ]}
            """, "/repo");

        var findings = aggregator.Merge(roslyn, ai);

        Assert.Equal(matches ? 3 : 4, findings.Count);
        var query = Assert.Single(findings, finding => finding.RuleId == "QueryExecuteInsideLoop");
        Assert.Equal(matches ? ["cmf-codereview", "ai-code-review"] : new[] { "cmf-codereview" },
            query.Origins.Select(origin => origin.Tool));
        Assert.Equal(roslyn[0].Fingerprint, query.Fingerprint);
        Assert.Null(query.CodeAnchor);
        Assert.Null(query.Origins[0].CodeAnchor);
        Assert.Equal(new[] { 110, 119 }, findings.Where(finding => finding.RuleId == "LoadInsideLoop")
            .Select(finding => finding.StartLine!.Value));
    }

    [Theory]
    [InlineData("", true, "factory.Create< IQueryObject >()")]
    [InlineData("", true, "query.Execute(false, null)")]
    [InlineData("query.Execute(false, null);", false, "query.Execute(false, null)")]
    [InlineData("query = factory.Create<IQueryObject>();", false, "factory.Create< IQueryObject >()")]
    [InlineData("Replace(ref query);", false, "factory.Create< IQueryObject >()")]
    [InlineData("var alias = query; alias.Execute(false, null);", false, "factory.Create< IQueryObject >()")]
    [InlineData("while (true) { query.Execute(false, null); }", false, "factory.Create< IQueryObject >()")]
    public void Merge_UsesSourceToLinkOnlyAnUnambiguousCreationAndExecution(
        string additionalCode, bool merge, string quotedOperation)
    {
        var root = Directory.CreateTempSubdirectory("cmf-pr-query-source-");
        var path = Path.Combine(root.FullName, "Queries.cs");
        try
        {
            File.WriteAllText(path, $$"""
                class Runner
                {
                    void Run()
                    {
                        foreach (var item in items)
                        {
                            IQueryObject query = factory.Create<IQueryObject>();
                            query.Filters.Add(item);
                            {{additionalCode}}
                            DataSet data = query.Execute(
                                false, null);
                            first.Load();
                            second.Load();
                        }
                    }
                }
                """);
            var aggregator = new DiagnosticAggregator();
            var roslyn = aggregator.ReadRoslyn("""
                {"Findings":[
                  {"RelativePath":"Queries.cs","LineNumber":10,"Severity":"High",
                   "Rule":"QueryExecuteInsideLoop","Description":"Execution in a loop","Snippet":"DataSet data = query.Execute("},
                  {"RelativePath":"Queries.cs","LineNumber":12,"Severity":"High",
                   "Rule":"LoadInsideLoop","Description":"Load inside a loop","Snippet":"first.Load();"},
                  {"RelativePath":"Queries.cs","LineNumber":13,"Severity":"High",
                   "Rule":"LoadInsideLoop","Description":"Load inside a loop","Snippet":"second.Load();"}
                ]}
                """, root.FullName);
            var ai = aggregator.ReadAiReview($$"""
                {"comments":[{"file":"Queries.cs","line":7,"type":"performance",
                 "comment":"Calling `{{quotedOperation}}` inside the loop.",
                 "suggestion":"The query object is built and executed for every item. Batch the inputs."}]}
                """, root.FullName);

            var findings = aggregator.Merge(roslyn, ai);

            Assert.Equal(merge ? 3 : 4, findings.Count);
            var query = Assert.Single(findings, finding => finding.RuleId == "QueryExecuteInsideLoop");
            Assert.Equal(10, query.StartLine);
            Assert.Equal(merge ? 2 : 1, query.Origins.Count);
            Assert.Equal(new[] { 12, 13 }, findings.Where(finding => finding.RuleId == "LoadInsideLoop")
                .Select(finding => finding.StartLine!.Value));
        }
        finally
        {
            File.Delete(path);
            root.Delete();
        }
    }

    [Theory]
    [InlineData("performance", "orchestration-in-loop", "orchestration.TrackInMaterial(item)", 12, true, true)]
    [InlineData("bug", "orchestration-in-loop", "orchestration.TrackInMaterial(item)", 12, true, false)]
    [InlineData("performance", "load-in-loop", "orchestration.TrackInMaterial(item)", 12, true, false)]
    [InlineData("performance", "orchestration-in-loop", "other.TrackInMaterial(item)", 12, true, false)]
    [InlineData("performance", "orchestration-in-loop", "orchestration.TrackInMaterial(item)", 13, true, false)]
    [InlineData("performance", "orchestration-in-loop", "orchestration.TrackInMaterial(item)", 12, false, false)]
    public void Merge_ValidatesReferenceBeforeJoiningDifferentWording(string type, string kind, string expression,
        int line, bool validId, bool merge)
    {
        var aggregator = new DiagnosticAggregator();
        var roslyn = aggregator.ReadRoslyn("""
            [{"RelativePath":"Review.cs","LineNumber":12,"Severity":"High","Rule":"OrchestrationSingularInsideLoop",
              "Description":"Per-item orchestration call inside a loop","Snippet":"orchestration.TrackInMaterial(item);"}]
            """, "/repo");
        var ai = aggregator.ReadAiReview(System.Text.Json.JsonSerializer.Serialize(new
        {
            comments = new[]
            {
                new
                {
                    file = "Review.cs", line, type, comment = $"Repeated work at `{expression}` costs one call per item.",
                    roslynId = validId ? roslyn[0].Fingerprint : new string('a', 64), roslynKind = kind
                }
            }
        }), "/repo");

        var independent = aggregator.ReadAiReview("""
            {"comments":[{"file":"Review.cs","line":12,"type":"bug","comment":"The receiver may be null."}]}
            """, "/repo");
        var findings = aggregator.Merge(roslyn, ai, independent);

        Assert.Equal(merge ? 2 : 3, findings.Count);
        Assert.Equal(merge ? 2 : 1, findings.Single(finding => finding.Tool == "cmf-codereview").Origins.Count);
        Assert.Contains(findings, finding => finding.Message == "The receiver may be null.");
    }

    [Fact]
    public void Merge_PreservesAmbiguousOccurrencesInTheOfficialScannerArray()
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = """
            [
              {"RelativePath":"File.cs","LineNumber":12,"Snippet":"item.Load(); item.Load();","Severity":2,
               "Rule":"LoadInsideLoop","Description":"Per-item load appears inside a loop body."},
              {"RelativePath":"File.cs","LineNumber":12,"Snippet":"item.Load(); item.Load();","Severity":2,
               "Rule":"LoadInsideLoop","Description":"Per-item load appears inside a loop body."}
            ]
            """;
        const string ai = """
            {"comments":[{"file":"File.cs","line":12,"type":"performance","comment":"Calling `item.Load()` inside the loop."}]}
            """;

        var findings = aggregator.Merge(aggregator.ReadRoslyn(roslyn, "/repo"), aggregator.ReadAiReview(ai, "/repo"));

        Assert.Equal(3, findings.Count);
        Assert.Equal(3, findings.Select(finding => finding.Fingerprint).Distinct().Count());
        Assert.All(findings, finding => Assert.Single(finding.Origins));
        Assert.All(findings, finding => Assert.Null(finding.CodeAnchor));
    }

    [Fact]
    public void Merge_LeavesOtherProblemsAndOccurrencesOnTheSameLineSeparate()
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = """
            [
              {"RelativePath":"src/File.cs","LineNumber":12,"ColumnNumber":5,"CodeAnchor":"item.Load()",
               "Severity":"High","Rule":"LoadInsideLoop","Description":"Load-style call appears inside a loop body."},
              {"RelativePath":"src/File.cs","LineNumber":12,"ColumnNumber":18,"CodeAnchor":"other.Load()",
               "Severity":"High","Rule":"LoadInsideLoop","Description":"Load-style call appears inside a loop body."}
            ]
            """;
        const string ai = """
            {"comments":[
              {"file":"src/File.cs","line":12,"type":"performance","comment":"Calling `item.Load()` inside a loop."},
              {"file":"src/File.cs","line":12,"type":"bug","comment":"`item.Load()` can dereference a null receiver."},
              {"file":"src/File.cs","line":12,"type":"performance","comment":"Calling `other.Save()` inside a loop."}
            ]}
            """;

        var findings = aggregator.Merge(aggregator.ReadRoslyn(roslyn, "/repo"), aggregator.ReadAiReview(ai, "/repo"));

        Assert.Equal(4, findings.Count);
        Assert.Single(findings, finding => finding.Origins.Count == 2 && finding.StartColumn == 5);
        Assert.Single(findings, finding => finding.Origins.Count == 1 && finding.StartColumn == 18);
    }

    [Fact]
    public void Merge_LeavesIdenticalExpressionsAtDifferentColumnsUnresolved()
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = """
            [
              {"RelativePath":"File.cs","LineNumber":12,"ColumnNumber":5,"CodeAnchor":"item.Load()",
               "Severity":"High","Rule":"LoadInsideLoop","Description":"Load-style call appears inside a loop body."},
              {"RelativePath":"File.cs","LineNumber":12,"ColumnNumber":18,"CodeAnchor":"item.Load()",
               "Severity":"High","Rule":"LoadInsideLoop","Description":"Load-style call appears inside a loop body."}
            ]
            """;
        const string ai = """
            {"comments":[{"file":"File.cs","line":12,"type":"performance","comment":"Calling `item.Load()` inside the loop."}]}
            """;

        var findings = aggregator.Merge(aggregator.ReadRoslyn(roslyn, "/repo"), aggregator.ReadAiReview(ai, "/repo"));

        Assert.Equal(3, findings.Count);
        Assert.All(findings, finding => Assert.Single(finding.Origins));
    }

    [Theory]
    [InlineData("Directly instantiating `new Material()` bypasses the entity factory.", 1)]
    [InlineData("Directly instantiating `new Material()` bypasses the entity factory. The value also leaks.", 2)]
    [InlineData("Calling `new Material()` inside the loop.", 2)]
    public void Merge_RequiresTheSameIssueAndKeepsTheHighestSeverity(string comment, int expectedCount)
    {
        var aggregator = new DiagnosticAggregator();
        const string roslyn = """
            [{"RelativePath":"File.cs","LineNumber":12,"ColumnNumber":5,"CodeAnchor":"new Material()",
            "Severity":"Medium","Rule":"DirectEntityInstantiation","Description":"Entity object is instantiated directly."}]
            """;
        var ai = System.Text.Json.JsonSerializer.Serialize(new
        {
            comments = new[] { new { file = "File.cs", line = 12, type = "bug", comment } }
        });

        var findings = aggregator.Merge(aggregator.ReadRoslyn(roslyn, "/repo"), aggregator.ReadAiReview(ai, "/repo"));

        Assert.Equal(expectedCount, findings.Count);
        if (expectedCount == 1)
        {
            Assert.Equal(DiagnosticLevel.Error, findings[0].Level);
            Assert.Equal(DiagnosticLevel.Warning, findings[0].Origins[0].Level);
        }
    }

    [Fact]
    public void ReadAiReview_NormalizesWindowsPaths()
    {
        var aggregator = new DiagnosticAggregator();
        const string json = "{\"review\":{\"comments\":[{\"file\":\"C:\\\\repo\\\\src\\\\File.cs\",\"line\":4,\"type\":\"security\",\"comment\":\"Unsafe\"}]}}";

        var finding = Assert.Single(aggregator.ReadAiReview(json, "C:\\repo"));

        Assert.Equal("src/File.cs", finding.Path);
        Assert.Equal(4, finding.StartLine);
        Assert.Equal("Error", finding.Level.ToString());
    }

    [Fact]
    public void ReadAiReviewCliOutput_ParsesJsonWithProgressAndPreservesCommentText()
    {
        var aggregator = new DiagnosticAggregator();
        const string output = """
            Getting details for PR #123 {merge}
            {"unrelated": true}
            ⚠️ Diff truncated to 2000 lines per file.
            {
              "summary": "Review",
              "comments": [
                {"file":"/src/Fíle.cs","line":12,"type":"bug","comment":"Check {input}.\nSecond line.","suggestion":"Validate input."},
                {"file":"src/Other.cs","line":null,"type":"style","comment":"Improve naming."}
              ],
              "timestamp": "2026-12-07T10:00:00"
            }

            DRY-RUN mode: No comments were posted to the PR.
            """;

        var (findings, coverageWarning, _) = aggregator.ReadAiReviewCliOutput(output, "C:\\repo");

        Assert.Equal(2, findings.Count);
        Assert.Equal("src/Fíle.cs", findings[0].Path);
        Assert.Equal(12, findings[0].StartLine);
        Assert.Equal("Check {input}.\nSecond line.", findings[0].Message);
        Assert.Equal("Validate input.", findings[0].Suggestion);
        Assert.Null(findings[1].StartLine);
        Assert.Equal("The AI CLI truncated the diff.", coverageWarning);
    }

    [Theory]
    [InlineData("{\"summary\":\"Model output\",\"comments\":[]}", false)]
    [InlineData("{\"comments\":[],\"complete\":true}", true)]
    public void ReadAiReviewCliOutput_RequiresExplicitCoverageForResolution(string output, bool complete)
    {
        var (findings, coverageWarning, _) = new DiagnosticAggregator().ReadAiReviewCliOutput(
            output, "/repo", requireVerifiedCoverage: true);

        Assert.Empty(findings);
        Assert.Equal(complete, coverageWarning is null);
    }

    [Theory]
    [InlineData(413, true)]
    [InlineData(100, false)]
    public void ReadAiReviewCliOutput_ReportsIterationCoverage(int reviewed, bool complete)
    {
        var output = $$"""
            {"comments":[],"complete":true,"coverage":{
                "iteration":3,"changedFiles":413,"reviewableFiles":413,"submittedFiles":413,"reviewedFiles":{{reviewed}}
            }
            }
            """;

        var (findings, coverageWarning, coverage) = new DiagnosticAggregator().ReadAiReviewCliOutput(output, "/repo");

        Assert.Empty(findings);
        Assert.NotNull(coverage);
        Assert.Equal(3, coverage.Iteration);
        Assert.Equal(413, coverage.ChangedFiles);
        Assert.Equal(413, coverage.SubmittedFiles);
        Assert.Equal(reviewed, coverage.ReviewedFiles);
        Assert.Equal(complete, coverageWarning is null);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(",\"submittedFiles\":412", false)]
    [InlineData(",\"submittedFiles\":414", false)]
    [InlineData(",\"submittedFiles\":null", false)]
    [InlineData(",\"submittedFiles\":\"413\"", false)]
    public void ReadAiReviewCliOutput_RequiresConsistentCoverageMetadata(string submitted, bool complete)
    {
        var output = $$"""
            {"comments":[],"complete":true,"coverage":{
                "iteration":3,"changedFiles":413,"reviewableFiles":413,"reviewedFiles":413{{submitted}}
            }
            }
            """;

        var (_, coverageWarning, coverage) = new DiagnosticAggregator().ReadAiReviewCliOutput(
            output, "/repo", requireVerifiedCoverage: true);

        Assert.Equal(complete, coverageWarning is null);
        Assert.Equal(complete, coverage is not null);
    }

    [Theory]
    [InlineData("AI Review Comments (1):\n  1) Bug\n       One issue")]
    [InlineData("{\"comments\": [}")]
    [InlineData("{\"comments\":[{\"type\":\"bug\"}]}")]
    public void ReadAiReviewCliOutput_RejectsMissingOrInvalidJson(string output)
    {
        var aggregator = new DiagnosticAggregator();
        Assert.Throws<FormatException>(() => aggregator.ReadAiReviewCliOutput(output, "C:\\repo"));
    }

    [Theory]
    [InlineData("{\"summary\":\"No findings\",\"comments\":[]}")]
    [InlineData("⚠️ PR contains no code changes.")]
    [InlineData("⚠️ No local code changes found to review.")]
    [InlineData("⚠️ No eligible code changes found after filtering.")]
    [InlineData("⚠️ After filtering additions only, the diff is empty. No new code to review.")]
    public void ReadAiReviewCliOutput_HandlesSuccessfulReviewWithoutFindings(string output)
    {
        var aggregator = new DiagnosticAggregator();
        var (findings, coverageWarning, _) = aggregator.ReadAiReviewCliOutput(output, "C:\\repo");
        Assert.Empty(findings);
        Assert.Null(coverageWarning);
    }
}
