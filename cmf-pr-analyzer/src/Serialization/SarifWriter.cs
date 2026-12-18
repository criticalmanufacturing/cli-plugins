using System.Text.Json;
using System.Text.Json.Serialization;
using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Serialization;

public static class SarifWriter
{
    public static string Serialize(IReadOnlyCollection<Diagnostic> diagnostics, IReadOnlyCollection<AnalyzerRun>? analyzerRuns = null,
        OfficialAiPolicyInfo? aiPolicy = null)
    {
        var rules = diagnostics
            .Select(diagnostic => diagnostic.RuleId)
            .Distinct(StringComparer.Ordinal)
            .Select(ruleId => new
            {
                id = ruleId,
                name = ruleId,
                shortDescription = new { text = ruleId }
            })
            .ToArray();

        var results = diagnostics.Select(diagnostic => new
        {
            ruleId = diagnostic.RuleId,
            level = diagnostic.Level.ToString().ToLowerInvariant(),
            message = new { text = BuildMessage(diagnostic) },
            fingerprints = new { primaryLocationLineHash = diagnostic.Fingerprint },
            properties = new
            {
                origins = diagnostic.Origins.Select(origin => new
                {
                    tool = origin.Tool,
                    ruleId = origin.RuleId,
                    message = origin.Message,
                    level = origin.Level.ToString().ToLowerInvariant(),
                    startLine = origin.StartLine,
                    startColumn = origin.StartColumn,
                    suggestion = origin.Suggestion,
                    fingerprint = origin.Fingerprint,
                    codeAnchor = origin.CodeAnchor
                })
            },
            locations = string.IsNullOrWhiteSpace(diagnostic.Path) || diagnostic.StartLine is not > 0
                ? Array.Empty<object>()
                : new object[]
                {
                    new
                    {
                        physicalLocation = new
                        {
                            artifactLocation = new { uri = EncodeArtifactUri(diagnostic.Path!) },
                            region = new
                            {
                                startLine = diagnostic.StartLine,
                                startColumn = diagnostic.StartColumn is > 0 ? diagnostic.StartColumn : null
                            }
                        }
                    }
                }
        }).ToArray();

        var payload = new
        {
            version = "2.1.0",
            runs = new[]
            {
                new
                {
                    tool = new
                    {
                        driver = new
                        {
                            name = "cmf-pr-analyzer",
                            informationUri = "https://github.com/criticalmanufacturing/cli-plugins",
                            rules
                        }
                    },
                    results,
                    invocations = analyzerRuns is { Count: > 0 } ? analyzerRuns.Select(run => new
                    {
                        executionSuccessful = run.Status != AnalyzerRunStatus.Failed,
                        properties = new
                        {
                            analyzer = run.Tool,
                            status = run.Status.ToString(),
                            reviewPolicy = run.Tool == "ai-code-review" && aiPolicy is { } policy ? new
                            {
                                version = policy.Version,
                                model = policy.Model,
                                region = policy.Region,
                                promptSha256 = policy.PromptSha256,
                                packageVersion = policy.PackageVersion,
                                projectScope = policy.ProjectScope is { } scope ? new
                                {
                                    source = scope.Source,
                                    sha256 = scope.Sha256,
                                    rules = scope.Rules
                                } : null
                            } : null,
                            coverage = run.Coverage is { } coverage ? new
                            {
                                iteration = coverage.Iteration,
                                changedFiles = coverage.ChangedFiles,
                                reviewableFiles = coverage.ReviewableFiles,
                                submittedFiles = coverage.SubmittedFiles,
                                reviewedFiles = coverage.ReviewedFiles,
                                excludedFiles = coverage.ExcludedFiles,
                                filesWithoutAdditions = coverage.FilesWithoutAdditions
                            } : null
                        },
                        toolExecutionNotifications = run.Message is null ? null : new[]
                        {
                            new
                            {
                                level = run.Status switch
                                {
                                    AnalyzerRunStatus.Failed => "error",
                                    AnalyzerRunStatus.Skipped => "note",
                                    _ => "warning"
                                },
                                message = new { text = run.Message }
                            }
                        }
                    }).ToArray() : null
                }
            }
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
    }

    private static string EncodeArtifactUri(string path) =>
        string.Join("/", path.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));

    private static string BuildMessage(Diagnostic diagnostic) =>
        string.IsNullOrWhiteSpace(diagnostic.Suggestion)
            ? diagnostic.Message
            : $"{diagnostic.Message}\n\nSuggestion: {diagnostic.Suggestion}";

    public static void Write(string path, IReadOnlyCollection<Diagnostic> diagnostics, IReadOnlyCollection<AnalyzerRun>? analyzerRuns = null,
        OfficialAiPolicyInfo? aiPolicy = null)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, Serialize(diagnostics, analyzerRuns, aiPolicy));
    }
}
