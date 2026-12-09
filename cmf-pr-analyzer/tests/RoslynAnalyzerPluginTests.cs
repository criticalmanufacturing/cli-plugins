using System.Diagnostics;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Plugins;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class RoslynAnalyzerPluginTests
{
    [Fact]
    public async Task AnalyzeAsync_SkipsDiffWithoutCSharpBeforeStartingTheScanner()
    {
        var root = Directory.CreateTempSubdirectory("cmf-pr-static-scope-");
        try
        {
            var changed = Path.Combine(root.FullName, "changed.txt");
            await File.WriteAllLinesAsync(changed, ["Builds/PR-Changes.yml", "docs/README.md"]);
            var context = new AnalyzerContext(root.FullName, changed, "missing-scanner.csproj", "ai-review",
                null, null, TimeSpan.FromSeconds(10));
            var run = await new RoslynAnalyzerPlugin(new ProcessRunner(), new DiagnosticAggregator()).AnalyzeAsync(context);
            Assert.Equal(AnalyzerRunStatus.Skipped, run.Status);
            Assert.Equal("No C# files changed.", run.Message);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_ResolvesRelativeProjectBeforeChangingWorkingDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"pr-analyzer-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            var project = Path.Combine(directory, "scanner.csproj");
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net8.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), """
                System.Console.Write(System.IO.File.ReadAllText("scanner-stdout.txt"));
                System.Console.Error.Write(System.IO.File.ReadAllText("scanner-stderr.txt"));
                """);

            using var build = Process.Start(new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "build", project, "--configuration", "Release", "--ignore-failed-sources" }
            })!;
            var standardOutput = build.StandardOutput.ReadToEndAsync();
            var standardError = build.StandardError.ReadToEndAsync();
            await build.WaitForExitAsync();
            Assert.True(build.ExitCode == 0, $"{await standardOutput}\n{await standardError}");

            var context = new AnalyzerContext(
                directory,
                null,
                Path.GetRelativePath(Directory.GetCurrentDirectory(), project),
                "ai-review",
                null,
                null,
                TimeSpan.FromSeconds(60));
            var plugin = new RoslynAnalyzerPlugin(new ProcessRunner(), new DiagnosticAggregator());

            foreach (var (standard, error, expected) in new[]
            {
                ("[]", "", AnalyzerRunStatus.Complete),
                ("[]", "warning: no .cs files found under the resolved scan roots", AnalyzerRunStatus.Partial),
                ("[]", "warning: skipping unreadable file", AnalyzerRunStatus.Partial),
                ("""{"schemaVersion":1,"tool":"cmf-codereview","status":"partial","warnings":["no-source-files"],"findings":[]}""", "", AnalyzerRunStatus.Partial),
                ("""{"schemaVersion":1,"tool":"cmf-codereview","status":"partial","warnings":["no-cmf-scan-roots"],"findings":[]}""", "", AnalyzerRunStatus.Partial),
                ("{}", "", AnalyzerRunStatus.Failed)
            })
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "scanner-stdout.txt"), standard);
                await File.WriteAllTextAsync(Path.Combine(directory, "scanner-stderr.txt"), error);
                var run = await plugin.AnalyzeAsync(context);
                Assert.Equal(expected, run.Status);
                Assert.Empty(run.Findings);
                if (expected == AnalyzerRunStatus.Failed)
                {
                    Assert.Contains("invalid findings JSON", run.Message);
                }
                if (standard.Contains("no-cmf-scan-roots", StringComparison.Ordinal))
                {
                    Assert.Contains("No directories match the CMF scan scope", run.Message);
                }
            }

            const string nativeReport = """
                {
                  "Findings": [
                    {"Rule":"LoadInsideLoop","Description":"Native finding","Severity":2,"RelativePath":"Example.cs",
                     "LineNumber":9,"Snippet":"item.Load();","ActionGroups":["ExampleGroup"],"ServiceEndpoint":"ExampleEndpoint"}
                  ],
                  "ActionGroupSummaries": []
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(directory, "scanner-stdout.txt"), nativeReport);
            await File.WriteAllTextAsync(Path.Combine(directory, "scanner-stderr.txt"), "");
            var sarif = Path.Combine(directory, "native-review.sarif");
            var result = await new ProcessRunner().RunAsync("dotnet",
                [typeof(AnalyzerRun).Assembly.Location, "analyze", "--run-roslyn", "--all-files",
                    "--roslyn-project", project, "--output", sarif],
                directory, TimeSpan.FromSeconds(60), new Dictionary<string, string?>
                {
                    ["SYSTEM_PULLREQUEST_PULLREQUESTID"] = null
                });

            Assert.True(result.ExitCode == 0, result.StandardError);
            var nativePath = Path.ChangeExtension(sarif, ".roslyn.json");
            Assert.Contains($"Native Roslyn report: {nativePath}", result.StandardError);
            Assert.Equal(nativeReport, await File.ReadAllTextAsync(nativePath));
            Assert.Contains("Native finding", await File.ReadAllTextAsync(sarif));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
