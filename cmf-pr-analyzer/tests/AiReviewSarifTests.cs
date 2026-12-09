using System.Text.Json;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Plugins;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class AiReviewSarifTests
{
    [Fact]
    public async Task AiReview_CompletesWhenTheAdapterStreamsRoslynProgress()
    {
        var directory = Directory.CreateTempSubdirectory("cmf-pr-ai-progress-");
        var script = Path.Combine(directory.FullName, "pr-review");
        try
        {
            await File.WriteAllTextAsync(script, """
                console.error("CMF_PR_AI_PROGRESS: Attached 1 Roslyn hints to a review bundle.");
                console.log(JSON.stringify({ schemaVersion: 1, tool: "ai-code-review", status: "complete", comments: [] }));
                """);
            var reviewer = new AiReviewAnalyzerPlugin(new ProcessRunner(), new DiagnosticAggregator());
            var context = new AnalyzerContext(directory.FullName, null, null, "node", "42", null, TimeSpan.FromSeconds(15));

            var result = await reviewer.AnalyzeAsync(context);

            Assert.Equal(AnalyzerRunStatus.Complete, result.Status);
            Assert.Empty(result.Findings);
        }
        finally
        {
            File.Delete(script);
            directory.Delete();
        }
    }

    [Fact]
    public void AiComments_AreNormalizedAndSerializedAsSarifResults()
    {
        var aggregator = new DiagnosticAggregator();
        const string json = "{\"review\":{\"comments\":[" +
            "{\"file\":\"src/File.cs\",\"line\":7,\"type\":\"bug\",\"comment\":\"Unsafe\",\"suggestion\":\"Validate\"}," +
            "{\"file\":\"src/Other.cs\",\"line\":0,\"type\":\"style\",\"comment\":\"Improve naming\"}]}}";

        var diagnostics = aggregator.ReadAiReview(json, "C:\\repo");
        using var document = JsonDocument.Parse(SarifWriter.Serialize(diagnostics));
        var results = document.RootElement.GetProperty("runs")[0].GetProperty("results");

        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal("error", results[0].GetProperty("level").GetString());
        Assert.Equal("src/File.cs", results[0].GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString());
        Assert.Equal(7, results[0].GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("region").GetProperty("startLine").GetInt32());
        Assert.Empty(results[1].GetProperty("locations").EnumerateArray());
    }
}
