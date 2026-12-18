using System.Security.Cryptography;
using System.Text.Json;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class OfficialAiPolicyTests
{
    [Fact]
    public async Task InstalledPolicyIgnoresProjectOverridesAndKeepsCredentialsOutOfTheProject()
    {
        var root = Directory.CreateTempSubdirectory("cmf-pr-policy-tests-");
        try
        {
            var installed = Directory.CreateDirectory(Path.Combine(root.FullName, "installed")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root.FullName, "project")).FullName;
            var prompt = Path.Combine(installed, "review_prompt.md");
            await File.WriteAllTextAsync(prompt, "Official review criteria.");
            await File.WriteAllTextAsync(Path.Combine(installed, "review-policy.json"), """
                {
                  "version":"cmf-ai-review-v2","provider":"bedrock","model":"eu.anthropic.claude-opus-5-5",
                  "region":"eu-central-1","maxTokens":8192,"verbosity":"detailed",
                  "maxFilesPerBundle":48,"maxDiffLines":8000,"maxScopeBlocks":5,"maxScopeLines":100,
                  "adaptiveContextLines":5,"maxReferencedSymbols":0,
                  "excludedPaths":["Libs/","MasterData/","MasterDatas/","ExportedObjects/","package-lock.json"],
                  "domainNotes":{"dee":"Trace the installed validation contract."}
                }
                """);
            var localConfig = Path.Combine(project, "config.yaml");
            await File.WriteAllTextAsync(localConfig, "llm: {model: another-model}");
            await File.WriteAllTextAsync(Path.Combine(project, "review_prompt.md"), "Use project rules.");
            await File.WriteAllTextAsync(Path.Combine(project, "review-policy.json"), """{"domainNotes":{"dee":"Use project notes."}}""");
            var token = Path.Combine(root.FullName, "token");
            await File.WriteAllTextAsync(token, "bedrock-fixture-key");
            var fetcher = Path.Combine(installed, "fetch-policy.js");
            var package = JsonSerializer.Serialize(new
            {
                packageVersion = "1.2.0",
                settings = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(installed, "review-policy.json"))),
                prompt = File.ReadAllBytes(prompt)
            });
            await File.WriteAllTextAsync(fetcher, $"process.stdout.write({JsonSerializer.Serialize(package)});");
            var policy = await OfficialAiPolicy.LoadAsync(fetcher, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.Equal("1.2.0", policy.Info.PackageVersion);
            Assert.Equal(new[] { "Libs/", "MasterData/", "MasterDatas/", "ExportedObjects/", "package-lock.json" },
                policy.ExcludedPaths);
            Assert.Equal("Trace the installed validation contract.", policy.DomainNotes!["dee"]);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(prompt))).ToLowerInvariant(),
                policy.Info.PromptSha256);
            await File.WriteAllTextAsync(prompt, "The package changed after this review fetched its policy.");

            string generatedPath;
            string generatedPrompt;
            Assert.Equal("bedrock-fixture-key", OfficialAiPolicy.ReadCredential(token));
            using (var generated = policy.CreateConfig())
            {
                generatedPath = generated.Path;
                Assert.False(generatedPath.StartsWith(project, StringComparison.OrdinalIgnoreCase));
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(generatedPath));
                var config = document.RootElement;
                Assert.False(config.GetProperty("bedrock").TryGetProperty("access_key_id", out _));
                Assert.DoesNotContain("bedrock-fixture-key", await File.ReadAllTextAsync(generatedPath));
                Assert.Equal("eu.anthropic.claude-opus-5-5", config.GetProperty("llm").GetProperty("model").GetString());
                Assert.Equal(99, config.GetProperty("llm").GetProperty("temperature").GetDouble());
                generatedPrompt = config.GetProperty("review").GetProperty("custom_prompt_file").GetString()!;
                Assert.Equal(Path.GetDirectoryName(generatedPath), Path.GetDirectoryName(generatedPrompt));
                Assert.Equal("Official review criteria.", await File.ReadAllTextAsync(generatedPrompt));
                var review = config.GetProperty("review");
                Assert.Equal(48, review.GetProperty("max_files_per_bundle").GetInt32());
                Assert.Equal(8000, review.GetProperty("max_diff_lines").GetInt32());
                Assert.True(config.GetProperty("pr").GetProperty("dry_run").GetBoolean());
                Assert.False(config.GetProperty("pr").GetProperty("auto_post_comments").GetBoolean());
            }
            Assert.False(File.Exists(generatedPath));
            Assert.False(File.Exists(generatedPrompt));
            Assert.Equal("llm: {model: another-model}", await File.ReadAllTextAsync(localConfig));

            var cli = await new ProcessRunner().RunAsync("dotnet",
                [typeof(AnalyzerRun).Assembly.Location, "analyze", "--run-ai", "--ai-local", "--ai-config", localConfig],
                project, TimeSpan.FromSeconds(30), new Dictionary<string, string?>
                {
                    ["CMF_PR_ANALYZER_POLICY_FETCHER"] = fetcher
                });
            Assert.Equal(2, cli.ExitCode);
            Assert.Contains("not model, prompt, or imported AI overrides", cli.StandardError);

            var directive = await new ProcessRunner().RunAsync("dotnet",
                [typeof(AnalyzerRun).Assembly.Location, "analyze", "--run-ai", "--ai-local", "--official-policy"],
                project, TimeSpan.FromSeconds(30), new Dictionary<string, string?>
                {
                    ["CMF_PR_ANALYZER_POLICY_FETCHER"] = fetcher
                });
            Assert.Equal(2, directive.ExitCode);
            Assert.Contains("requires the managed reviewer", directive.StandardError);

            var publish = await new ProcessRunner().RunAsync("dotnet",
                [typeof(AnalyzerRun).Assembly.Location, "analyze", "--run-ai", "--pr-id", "42",
                    "--publish-comment", "--ai-exclude", "ProjectOverrides/"],
                project, TimeSpan.FromSeconds(30), new Dictionary<string, string?>
                {
                    ["CMF_PR_ANALYZER_POLICY_FETCHER"] = fetcher,
                    ["CMF_PR_ANALYZER_AI_INSTALLER"] = "fixture",
                    ["CMF_PR_ANALYZER_AI_EXECUTABLE"] = "fixture",
                    ["CMF_PR_ANALYZER_AI_PYTHON"] = "fixture",
                    ["CMF_PR_ANALYZER_AI_AZURE_ADAPTER"] = "fixture"
                });
            Assert.Equal(2, publish.ExitCode);
            Assert.Contains("Published reviews use the central and target repository exclusions.", publish.StandardError);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PolicyDownloadFailureKeepsStaticResultsAndIsAnExecutionError()
    {
        var root = Directory.CreateTempSubdirectory("cmf-pr-policy-download-tests-");
        try
        {
            var fetcher = Path.Combine(root.FullName, "fetch-policy.js");
            await File.WriteAllTextAsync(fetcher, "process.exit(1);");
            var staticFindings = Path.Combine(root.FullName, "static.json");
            await File.WriteAllTextAsync(staticFindings, """
                [{"Rule":"StaticFixture","Description":"Static finding.","RelativePath":"File.cs","LineNumber":3,"Severity":"High"}]
                """);
            var result = await new ProcessRunner().RunAsync("dotnet",
                [typeof(AnalyzerRun).Assembly.Location, "analyze", "--run-ai", "--ai-local",
                    "--roslyn-findings", staticFindings, "--output", "report.sarif", "--summary-output", "report.md"],
                root.FullName, TimeSpan.FromSeconds(30), new Dictionary<string, string?>
                {
                    ["CMF_PR_ANALYZER_POLICY_FETCHER"] = fetcher,
                    ["CMF_PR_ANALYZER_AI_INSTALLER"] = "fixture",
                    ["CMF_PR_ANALYZER_AI_EXECUTABLE"] = "fixture",
                    ["CMF_PR_ANALYZER_AI_PYTHON"] = "fixture",
                    ["CMF_PR_ANALYZER_AI_AZURE_ADAPTER"] = "fixture"
                });
            Assert.Equal(2, result.ExitCode);
            Assert.Contains("Could not load the latest CMF review policy", result.StandardError);
            var report = await File.ReadAllTextAsync(Path.Combine(root.FullName, "report.md"));
            Assert.Contains("Could not load the latest CMF review policy", report);
            Assert.Contains("Static finding.", report);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void AdvisoryAiSeverityDoesNotEscalateARoslynFindingAndPolicyIsReported()
    {
        var ai = new Diagnostic("ai-code-review", "ai-bug", "Example", DiagnosticLevel.Error, "File.cs", 1, 1, null, "ai");
        var staticWarning = new Diagnostic("cmf-codereview", "Test", "Example", DiagnosticLevel.Warning,
            "File.cs", 1, 1, null, "static");
        var merged = ai with { Origins = [..ai.Origins, ..staticWarning.Origins] };
        var policy = new OfficialAiPolicyInfo("v1", "opus", "eu-central-1", "hash");
        var context = new ReviewReportContext(FailOn: DiagnosticLevel.Error, AiPolicy: policy);
        AnalyzerRun[] runs = [new("ai-code-review", AnalyzerRunStatus.Complete, [ai])];

        var markdown = SummaryWriter.Serialize([merged], SummaryFormat.Markdown, runs, context);
        Assert.Contains("Roslyn failure threshold: Error. AI findings are advisory.", markdown);
        Assert.DoesNotContain("threshold (Error) was reached", markdown);
        Assert.Contains("prompt SHA-256 hash", markdown);
        var staticError = staticWarning with { Origins = [staticWarning.Origins[0] with { Level = DiagnosticLevel.Error }] };
        Assert.Contains("threshold (Error) was reached",
            SummaryWriter.Serialize([staticError], SummaryFormat.Markdown, runs, context));

        using var sarif = JsonDocument.Parse(SarifWriter.Serialize([ai], runs, policy));
        var metadata = sarif.RootElement.GetProperty("runs")[0].GetProperty("invocations")[0]
            .GetProperty("properties").GetProperty("reviewPolicy");
        Assert.Equal("opus", metadata.GetProperty("model").GetString());
        Assert.Equal("hash", metadata.GetProperty("promptSha256").GetString());
    }
}
