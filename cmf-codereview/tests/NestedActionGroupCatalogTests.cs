using Cmf.Cli.Plugin.CodeReview;
using Cmf.Cli.Plugin.CodeReview.Models;
using Xunit;

namespace codereview.tests;

public class NestedActionGroupCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarkdownSummary_HasMatchingHeaderDelimiterAndBodyColumns(bool detailed)
    {
        List<ActionGroupSummary> summaries = [new()
        {
            ActionGroup = "Example|Group.Pre",
            DeeCount = 1,
            RiskLevel = Cmf.Cli.Plugin.CodeReview.Enums.ActionGroupRiskLevel.Low,
            Dees = ["ExampleDee"],
            TriggeredActionGroups = ["Nested|Group.Post"]
        }];
        var report = detailed
            ? CmReportGenerator.BuildDetailedReport([], "title", "summary", summaries)
            : CmReportGenerator.BuildStandardReport([], "title", "summary", summaries);
        var summary = report[report.IndexOf("## Action Group Summary", StringComparison.Ordinal)..];
        var rows = summary.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith('|')).ToArray();

        Assert.Equal(3, rows.Length);
        Assert.Contains("Also Triggers", rows[0]);
        Assert.All(rows, row => Assert.Equal(7, row.Trim('|').Split('|').Length));
        Assert.All(rows[1].Trim('|').Split('|'), cell => Assert.Matches("^:?-{3,}:?$", cell.Trim()));
        Assert.Contains("Example&#124;Group.Pre", rows[2]);
        Assert.Contains("Nested&#124;Group.Post", rows[2]);
    }

    [Fact]
    public void SummariesAndAllReports_RetainTransitiveCatalogKnowledge()
    {
        var map = new Dictionary<string, List<ActionGroupInfo>>
        {
            ["ExampleDee"] = [new() { ActionGroup = "Platform.MaterialManagement.ComplexTrackOutMaterials.Pre", SourceLocation = "orders.json" }]
        };
        var summaries = MasterDataActionGroupResolver.Summarize(map,
            nestedActionGroupEdges: NestedActionGroupCatalog.BuildEdgeMap(NestedActionGroupCatalog.LoadDefaults()));
        Assert.Contains("DataCollectionInstance.PerformImmediate", Assert.Single(summaries).TriggeredActionGroups);
        var reports = new[]
        {
            CmReportGenerator.BuildStandardReport([], "title", "summary", summaries),
            CmReportGenerator.BuildDetailedReport([], "title", "summary", summaries),
            CmHtmlReportGenerator.BuildStandardReport([], "title", "summary", summaries),
            CmHtmlReportGenerator.BuildDetailedReport([], "title", "summary", summaries),
            CmSarifReportGenerator.BuildStandardReport([], "title", "summary", summaries)
        };
        Assert.All(reports, report => Assert.Contains("DataCollectionInstance.PerformImmediate", report));
        var recorded = System.Text.Json.JsonSerializer.Serialize(summaries);
        Assert.Contains("TriggeredActionGroups", recorded);
    }

    [Fact]
    public void LoadDefaults_ResolvesConfiguredTrackOutChainTransitively()
    {
        var defaults = NestedActionGroupCatalog.LoadDefaults();
        var map = NestedActionGroupCatalog.BuildEdgeMap(defaults);

        var triggered = NestedActionGroupCatalog.ResolveTransitiveTriggered("ComplexTrackOutMaterials", map);

        Assert.Contains("TrackOutMaterials", triggered);
        Assert.Contains("MaterialCollection.TrackOut", triggered);
        Assert.Contains("MaterialCollection.MoveToNextStep", triggered);
        Assert.Contains("DataCollectionInstanceOrchestration.PerformImmediateDataCollection", triggered);
        Assert.Contains("DataCollectionInstance.PerformImmediate", triggered);
    }

    [Fact]
    public void LoadDefaults_ResolvesConfiguredDispatchAndTrackInChainTransitively()
    {
        var defaults = NestedActionGroupCatalog.LoadDefaults();
        var map = NestedActionGroupCatalog.BuildEdgeMap(defaults);

        var triggered = NestedActionGroupCatalog.ResolveTransitiveTriggered("ComplexDispatchAndTrackInMaterials", map);

        Assert.Contains("DataCollectionInstanceOrchestration.PerformImmediateDataCollection", triggered);
        Assert.Contains("DataCollectionInstance.PerformImmediate", triggered);
        Assert.Contains("DataCollectionInstanceOrchestration.OpenDataCollectionInstance", triggered);
        Assert.Contains("DataCollectionInstance.Open", triggered);
        Assert.Contains("MaterialCollection.TrackIn", triggered);
        Assert.Contains("MaterialCollection.Dispatch", triggered);
    }

    [Fact]
    public void BuildEdgeMap_OverrideForExistingOuter_ReplacesDefault()
    {
        var defaults = new List<NestedActionGroupEdge> { new() { Outer = "ComplexFoo", Nested = new() { "OldNested" } } };
        var overrides = new List<NestedActionGroupEdge> { new() { Outer = "ComplexFoo", Nested = new() { "NewNested" } } };

        var map = NestedActionGroupCatalog.BuildEdgeMap(defaults, overrides);

        Assert.Equal(new[] { "NewNested" }, map["ComplexFoo"]);
    }

    [Fact]
    public void BuildEdgeMap_OverrideForNewOuter_IsAdded()
    {
        var defaults = new List<NestedActionGroupEdge> { new() { Outer = "ComplexFoo", Nested = new() { "Foo" } } };
        var overrides = new List<NestedActionGroupEdge> { new() { Outer = "ComplexBar", Nested = new() { "Bar" } } };

        var map = NestedActionGroupCatalog.BuildEdgeMap(defaults, overrides);

        Assert.Equal(new[] { "Foo" }, map["ComplexFoo"]);
        Assert.Equal(new[] { "Bar" }, map["ComplexBar"]);
    }

    [Fact]
    public void BuildEdgeMap_NoOverrides_ReturnsDefaultsOnly()
    {
        var defaults = new List<NestedActionGroupEdge> { new() { Outer = "ComplexFoo", Nested = new() { "Foo" } } };

        var map = NestedActionGroupCatalog.BuildEdgeMap(defaults);

        Assert.Equal(new[] { "Foo" }, map["ComplexFoo"]);
    }

    [Fact]
    public void ResolveTransitiveTriggered_MultiHopChain_FlattensAllReachableNodes()
    {
        var map = new Dictionary<string, List<string>>
        {
            ["ComplexTrackOutAndMoveMaterialsToNextStep"] = new() { "ComplexTrackOutMaterials", "ComplexMoveMaterialsToNextStep" },
            ["ComplexTrackOutMaterials"] = new() { "MaterialCollection.TrackOut" },
            ["ComplexMoveMaterialsToNextStep"] = new() { "MaterialCollection.MoveToNextStep" }
        };

        var result = NestedActionGroupCatalog.ResolveTransitiveTriggered("ComplexTrackOutAndMoveMaterialsToNextStep", map);

        Assert.Equal(
            new[] { "ComplexTrackOutMaterials", "ComplexMoveMaterialsToNextStep", "MaterialCollection.TrackOut", "MaterialCollection.MoveToNextStep" },
            result);
    }

    [Fact]
    public void ResolveTransitiveTriggered_NoEntryForCandidate_ReturnsEmpty()
    {
        var map = new Dictionary<string, List<string>> { ["ComplexFoo"] = new() { "Foo" } };

        var result = NestedActionGroupCatalog.ResolveTransitiveTriggered("SomethingElse", map);

        Assert.Empty(result);
    }

    [Fact]
    public void ResolveTransitiveTriggered_CyclicalEdge_DoesNotInfiniteLoop()
    {
        var map = new Dictionary<string, List<string>>
        {
            ["A"] = new() { "B" },
            ["B"] = new() { "A" }
        };

        var result = NestedActionGroupCatalog.ResolveTransitiveTriggered("A", map);

        Assert.Equal(new[] { "B" }, result);
    }
}
