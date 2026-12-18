using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Services;

namespace Cmf.Cli.Plugin.PrAnalyzer.Plugins;

public sealed class AiReviewAnalyzerPlugin(ProcessRunner processRunner, DiagnosticAggregator aggregator,
    OfficialAiPolicy? officialPolicy = null, string? bedrockTokenFile = null,
    string? interactiveCredential = null) : IAnalyzerPlugin
{
    private static readonly Regex ProgressLine = new(
        @"\ACMF_PR_AI_PROGRESS: (Preparing the diff for [0-9]+ changed files\.|Processing [0-9]+ review bundles\.|Processed [0-9]+/[0-9]+ review bundles\.|Attached [0-9]+ Roslyn hints to a review bundle\.|Requested [0-9]+ bundles from Bedrock\. Reused [0-9]+ cached bundles\.|Retried [0-9]+ failed bundles\.|Splitting a review bundle and retrying its parts\.)\z",
        RegexOptions.CultureInvariant);
    private const string SharedFindingInstructions = """
        Report each issue independently. When the sole problem is a CM entity load, save,
        smart-table resolve, query execution, or CM orchestration call repeatedly incurring work in a loop, place the finding on the line
        of the operation itself (for a query, the Execute call) and use type
        "performance" and write the comment as
        "Calling `exact C# invocation` inside the loop." Replace the placeholder with the
        exact invocation from the code. Put impact and suggested changes in the suggestion.
        When the sole problem is direct CM entity construction that bypasses a factory, use
        type "bug" or "suggestion" and write
        "Directly instantiating `new Entity(...)` bypasses the entity factory." Use the exact
        construction expression. When the sole problem is loading a reference to read its
        foreign key, use type "performance" and write "`exact C# access` lazily loads the
        full entity only to read its foreign key id." When the sole problem is an excessive
        load depth, use type "performance" and write "`exact C# invocation` uses a load depth
        greater than one." Use the exact invocation including its arguments. Describe any
        separate per-iteration call as its own finding. Describe all other findings normally.
        """;

    public string Id => "ai-code-review";

    public async Task<AnalyzerRun> AnalyzeAsync(
        AnalyzerContext context,
        CancellationToken cancellationToken = default)
    {
        if (officialPolicy is null)
        {
            return await RunReviewAsync(context, null, null, cancellationToken);
        }

        string credential;
        OfficialAiPolicy.TemporaryConfig config;
        try
        {
            credential = OfficialAiPolicy.ReadCredential(bedrockTokenFile, interactiveCredential);
            config = officialPolicy.CreateConfig();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [], exception.Message);
        }

        using (config)
        {
            return await RunReviewAsync(context, config, credential, cancellationToken);
        }
    }

    private async Task<AnalyzerRun> RunReviewAsync(AnalyzerContext context, OfficialAiPolicy.TemporaryConfig? config,
        string? credential, CancellationToken cancellationToken)
    {
        var configPath = config?.Path ?? context.AiConfig;
        if (!context.AiLocal && string.IsNullOrWhiteSpace(context.AiPrId))
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                "A PR id is required. Use --ai-local to review local changes.");
        }

        if (context.AiLocal && (configPath is null || !File.Exists(configPath)))
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                "AI configuration is missing. Run cmf-pr-analyzer init or supply --ai-config.");
        }

        var arguments = context.AiLocal
            ? new List<string> { "local" }
            : new List<string> { "pr-review", context.AiPrId!, "--dry-run" };
        arguments.AddRange(["--format", "json", "--no-color"]);
        AddOptionalArgument(arguments, "--config", configPath);
        if (context.MatchStaticFindings)
        {
            arguments.AddRange(["--context", SharedFindingInstructions]);
        }

        string executable;
        try
        {
            executable = await ManagedAiReview.ResolveAsync(context.AiCommand, context.Timeout, processRunner, cancellationToken);
        }
        catch (AiPreparationException exception)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [], exception.Message);
        }
        var environment = new Dictionary<string, string?>
        {
            ["PYTHONIOENCODING"] = "utf-8",
            ["CMF_PR_AI_ROSLYN_CONTEXT"] = null,
            ["CMF_PR_AI_REVIEW_SECONDS"] = Math.Max(1, (int)context.Timeout.TotalSeconds - 20)
                .ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        environment["CMF_PR_AI_EXCLUDE_PATHS"] = officialPolicy is null
            ? null
            : JsonSerializer.Serialize(officialPolicy.ExcludedPaths.Concat(context.AiExcludedPaths ?? []));
        environment["CMF_PR_AI_DOMAIN_NOTES"] = officialPolicy?.DomainNotes is { Count: > 0 } notes
            ? JsonSerializer.Serialize(notes)
            : null;
        environment["CMF_PR_AI_ACTIONABLE_FINDINGS"] = officialPolicy?.ActionableFindingsOnly == true ? "1" : null;
        if (officialPolicy is not null)
        {
            environment[OfficialAiPolicy.CredentialVariable] = credential;
            environment["PYTHONHOME"] = null;
            environment["PYTHONPATH"] = null;
            environment["PYTHONNOUSERSITE"] = "1";
        }
        var python = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_PYTHON");
        var adapter = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_AZURE_ADAPTER");
        if (context.AiLocal && officialPolicy is not null)
        {
            var localAdapter = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_LOCAL_ADAPTER");
            if (string.IsNullOrEmpty(python) || string.IsNullOrEmpty(localAdapter))
            {
                return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                    "The local AI adapter is missing. Reinstall the analyzer from the CMF npm feed.");
            }

            executable = python;
            arguments.Insert(0, localAdapter);
        }

        if (!context.AiLocal && context.AzureDevOpsTarget is { } target && context.AiCommand == "ai-review" &&
            executable == Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_EXECUTABLE") &&
            !string.IsNullOrEmpty(python) && !string.IsNullOrEmpty(adapter))
        {
            if (context.VerifiedRevision is not { Iteration: > 0, Common: not null } revision)
            {
                return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                    "Azure DevOps did not provide a PR iteration with a source and common commit.");
            }

            executable = python;
            arguments.Insert(0, adapter);
            environment["CMF_PR_AI_COLLECTION"] = target.CollectionUrl;
            environment["CMF_PR_AI_PROJECT"] = target.Project;
            environment["CMF_PR_AI_REPOSITORY"] = target.Repository;
            environment["CMF_PR_AI_TOKEN"] = target.Token;
            environment["CMF_PR_AI_TOKEN_SCHEME"] = target.TokenScheme;
            environment["CMF_PR_AI_PR"] = target.Id;
            environment["CMF_PR_AI_ITERATION"] = revision.Iteration.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            environment["CMF_PR_AI_BASE"] = revision.Common;
            environment["CMF_PR_AI_SOURCE"] = revision.Source;
            environment["CMF_PR_AI_BUNDLE_CACHE"] = context.AiBundleCache;
        }
        if (officialPolicy is not null)
        {
            if (config is not null && executable == python && context.RoslynFindings.Count > 0)
            {
                WriteRoslynContext(config.RoslynContextPath, context.RoslynFindings);
                environment["CMF_PR_AI_ROSLYN_CONTEXT"] = config.RoslynContextPath;
            }
            var scope = context.AiLocal ? "local Git changes" : $"PR #{context.AiPrId}";
            Console.Error.WriteLine($"Reviewing {scope} with {officialPolicy.Info.Model}. Large diffs can take several minutes.");
        }

        ProcessResult result;
        try
        {
            result = await processRunner.RunAsync(executable, arguments, context.RepositoryRoot, context.Timeout,
                environment, cancellationToken, onStandardErrorLine: ReportProgress);
        }
        catch (TimeoutException)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                $"The AI review exceeded its {context.Timeout.TotalSeconds:0}-second limit. Retry with --timeout-seconds or review a smaller change.");
        }
        if (result.ExitCode != 0)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                $"The AI reviewer exited with code {result.ExitCode}. Check the configured provider, model and credentials.");
        }

        var (findings, status, message, coverage) = aggregator.ReadAiOutput(
            result.StandardOutput, context.RepositoryRoot, context.RequireVerifiedAiCoverage,
            officialPolicy?.ActionableFindingsOnly == true);
        if (context.VerifiedRevision?.Iteration is int iteration && coverage is not null && coverage.Iteration != iteration)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                "The AI review reported a different pull request iteration. Review the current iteration before publishing.");
        }
        if (status == AnalyzerRunStatus.Complete && coverage is { ChangedFiles: > 0, ReviewedFiles: 0 } &&
            coverage.ExcludedFiles == coverage.ChangedFiles)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Skipped, findings,
                "All changed files were excluded from AI review.", coverage);
        }
        return new AnalyzerRun(Id, status, findings, message, coverage);
    }

    private static void WriteRoslynContext(string path, IReadOnlyCollection<Diagnostic> findings)
    {
        var evidence = from finding in findings
            from origin in finding.Origins
            where finding.Path is not null && finding.StartLine is > 0 &&
                origin.RoslynContext is { Snippet: { } snippet } && !string.IsNullOrWhiteSpace(snippet)
            let context = origin.RoslynContext!
            let kind = FindingEquivalence.ReferenceKind(finding)
            from location in new[]
            {
                (Line: finding.StartLine, Text: context.Snippet, Column: origin.StartColumn),
                (Line: (int?)finding.QueryCreation?.Line, Text: finding.QueryCreation?.SourceLine, Column: (int?)null)
            }
            where location.Line is > 0 && !string.IsNullOrWhiteSpace(location.Text)
            select new
            {
                path = finding.Path,
                line = location.Line,
                column = location.Column,
                rule = origin.RuleId,
                findingLine = finding.StartLine,
                findingId = kind is null ? null : finding.Fingerprint,
                kind,
                lineHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(location.Text!.Trim()))).ToLowerInvariant(),
                severity = context.Severity,
                method = context.Method,
                baseSeverity = context.Escalation?.BaseSeverity,
                nestedLoopDepth = context.Escalation?.NestedLoopDepth,
                callerSideLoop = context.LoopExposure is not null,
                crossReference = context.CrossReference?.Kind
            };
        File.WriteAllText(path, JsonSerializer.Serialize(evidence));
    }

    private static void ReportProgress(string line)
    {
        var progress = ProgressLine.Match(line);
        if (progress.Success)
        {
            Console.Error.WriteLine(progress.Groups[1].Value);
        }
    }

    private static void AddOptionalArgument(List<string> arguments, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            arguments.AddRange([name, value]);
        }
    }

}
