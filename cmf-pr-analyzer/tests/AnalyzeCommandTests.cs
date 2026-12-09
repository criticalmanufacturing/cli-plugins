using System.Text.Json;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class AnalyzeCommandTests
{
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 2)]
    public async Task Analyze_SeparatesFindingsFromExecutionFailures(bool threshold, bool failedAnalyzer, int expected)
    {
        var repository = Directory.CreateTempSubdirectory("cmf-pr-exit-");
        try
        {
            var findings = Path.Combine(repository.FullName, "roslyn.json");
            var sarif = Path.Combine(repository.FullName, "review.sarif");
            var summary = Path.Combine(repository.FullName, "review.md");
            await File.WriteAllTextAsync(findings, """
                [{"Rule":"TestRule","Description":"Test finding","Severity":"High","RelativePath":"Thing.cs","LineNumber":1}]
                """);
            var arguments = new List<string>
            {
                typeof(AnalyzerRun).Assembly.Location, "analyze", "--roslyn-findings", findings,
                "--output", sarif, "--summary-output", summary
            };
            if (threshold)
            {
                arguments.AddRange(["--fail-on", "Error"]);
            }
            if (failedAnalyzer)
            {
                arguments.AddRange(["--run-ai", "--ai-local", "--ai-config", "missing.yaml"]);
            }

            var result = await new ProcessRunner().RunAsync("dotnet", arguments,
                repository.FullName, TimeSpan.FromSeconds(30));

            Assert.True(result.ExitCode == expected, $"Unexpected exit {result.ExitCode}: {result.StandardError}");
            var html = Path.ChangeExtension(summary, ".html");
            Assert.Contains($"HTML report: {html}", result.StandardError);
            Assert.Contains("Test finding", await File.ReadAllTextAsync(html));
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(sarif));
            var run = report.RootElement.GetProperty("runs")[0];
            var finding = Assert.Single(run.GetProperty("results").EnumerateArray());
            Assert.Equal("TestRule", finding.GetProperty("ruleId").GetString());
            if (failedAnalyzer)
            {
                var invocation = Assert.Single(run.GetProperty("invocations").EnumerateArray());
                Assert.False(invocation.GetProperty("executionSuccessful").GetBoolean());
                var notification = Assert.Single(invocation.GetProperty("toolExecutionNotifications").EnumerateArray());
                Assert.Equal("error", notification.GetProperty("level").GetString());
                Assert.Contains("AI configuration is missing", await File.ReadAllTextAsync(summary));
            }
        }
        finally
        {
            repository.Delete(recursive: true);
        }
    }
}
