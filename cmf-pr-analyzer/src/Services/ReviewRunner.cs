using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Plugins;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

internal static class ReviewRunner
{
    internal const int ExecutionError = 2;

    internal static async Task<int> RunAsync(
        ReviewRequest request, string? interactiveBedrockCredential, CancellationToken cancellationToken)
    {
        var repositoryRoot = Path.GetFullPath(request.RepositoryRoot);
        var roslynFindings = request.RoslynFindings;
        var aiReview = request.AiReview;
        var output = ResolveOutputPath(repositoryRoot, request.Output);
        var runRoslyn = request.RunRoslyn;
        var changedFilesList = request.ChangedFilesList;
        var diffBase = request.DiffBase;
        var allFiles = request.AllFiles;
        var runAi = request.RunAi;
        var aiLocal = request.AiLocal;
        var aiCommand = request.AiCommand;
        var pullRequestId = request.PullRequestId;
        var aiPrId = pullRequestId ?? Environment.GetEnvironmentVariable("SYSTEM_PULLREQUEST_PULLREQUESTID");
        var aiConfigOverride = request.AiConfigOverride;
        var policyFetcher = Environment.GetEnvironmentVariable(OfficialAiPolicy.FetcherVariable);
        var useOfficialPolicy = runAi && (request.RequireOfficialPolicy || !string.IsNullOrWhiteSpace(policyFetcher));
        var bedrockTokenFile = request.BedrockTokenFile
            ?? (useOfficialPolicy ? Environment.GetEnvironmentVariable(OfficialAiPolicy.CredentialFileVariable) : null);
        if (!useOfficialPolicy && (request.RequireOfficialPolicy || bedrockTokenFile is not null))
        {
            throw new ArgumentException("--official-policy and --bedrock-token-file require AI review with the CMF npm package.");
        }
        if (useOfficialPolicy && (aiConfigOverride is not null || aiReview is not null || aiCommand != "ai-review"))
        {
            throw new ArgumentException("The official AI policy uses the managed reviewer and accepts only Bedrock credentials, not model, prompt, or imported AI overrides.");
        }
        var summaryOutput = ResolveOptionalOutputPath(repositoryRoot, request.SummaryOutput);
        var summaryFormat = request.SummaryFormat;
        var htmlOutput = summaryOutput is null || summaryFormat == SummaryFormat.Html
            ? summaryOutput
            : string.Equals(Path.GetExtension(summaryOutput), ".html", StringComparison.OrdinalIgnoreCase)
                ? summaryOutput + ".html"
                : Path.ChangeExtension(summaryOutput, ".html");
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(output, summaryOutput, pathComparison) || string.Equals(output, htmlOutput, pathComparison))
        {
            throw new ArgumentException("The SARIF output and report paths must be different.");
        }
        var nativeRoslynOutput = runRoslyn && string.IsNullOrWhiteSpace(aiPrId) && !request.PublishComment
            ? Path.ChangeExtension(output, ".roslyn.json") : null;
        if (nativeRoslynOutput is not null &&
            new[] { summaryOutput, htmlOutput, roslynFindings, aiReview, ResolveOptionalOutputPath(repositoryRoot, changedFilesList) }
                .Any(path => !string.IsNullOrWhiteSpace(path) &&
                    string.Equals(nativeRoslynOutput, Path.GetFullPath(path), pathComparison)))
        {
            throw new ArgumentException("The native Roslyn output path must be different from the other report and input paths.");
        }
        var publishComment = request.PublishComment;
        var aiBundleCache = request.AiBundleCache;
        var aiExclusions = request.AiExclusions.Select(ProjectAiScope.Normalize).ToArray();
        if (aiExclusions.Length > 0 && !useOfficialPolicy)
        {
            throw new ArgumentException("--ai-exclude requires AI review with the CMF npm package.");
        }
        if (aiExclusions.Length > 0 && publishComment)
        {
            throw new ArgumentException("--ai-exclude is available for local reviews and PR dry-runs. Published reviews use the central and target repository exclusions.");
        }
        if (useOfficialPolicy && !ManagedAiReview.CanReviewAzure(aiCommand))
        {
            throw new InvalidOperationException("The official AI policy requires the managed reviewer from the CMF npm package.");
        }
        var aiConfig = useOfficialPolicy ? null : ResolveAiConfig(repositoryRoot, aiConfigOverride);
        if (aiBundleCache is not null && (!useOfficialPolicy || aiLocal || string.IsNullOrWhiteSpace(aiPrId) || publishComment))
        {
            throw new ArgumentException("--ai-bundle-cache requires a managed Azure PR dry-run with the official AI policy.");
        }

        if (aiLocal && (!runAi || !string.IsNullOrWhiteSpace(pullRequestId) || publishComment))
        {
            throw new ArgumentException("--ai-local requires --run-ai and cannot be used with --pr-id or --publish-comment.");
        }
        if (request.AttachWorkItems && (aiLocal || string.IsNullOrWhiteSpace(aiPrId)))
        {
            throw new ArgumentException("--attach-work-items requires a pull request review.");
        }

        var timeout = ReadTimeout(request.TimeoutSeconds);
        OfficialAiPolicy? officialPolicy = null;
        string? policyError = null;
        if (useOfficialPolicy)
        {
            try
            {
                officialPolicy = await OfficialAiPolicy.LoadAsync(policyFetcher, timeout, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
            {
                policyError = exception.Message;
            }
        }
        PullRequestTarget? target = null;
        PullRequestRevision? revision = null;
        if (publishComment || request.AttachWorkItems || (runAi && !aiLocal && !string.IsNullOrWhiteSpace(aiPrId)))
        {
            var collectionUri = request.AzureDevOpsUrl ?? Environment.GetEnvironmentVariable("AZURE_DEVOPS_URL") ?? Environment.GetEnvironmentVariable("SYSTEM_COLLECTIONURI");
            var project = request.AzureDevOpsProject ?? Environment.GetEnvironmentVariable("AZURE_DEVOPS_PROJECT") ?? Environment.GetEnvironmentVariable("SYSTEM_TEAMPROJECT");
            var repository = request.AzureDevOpsRepository ?? Environment.GetEnvironmentVariable("AZURE_DEVOPS_REPOSITORY") ?? Environment.GetEnvironmentVariable("BUILD_REPOSITORY_ID");
            var token = !string.IsNullOrWhiteSpace(request.AzureDevOpsTokenFile)
                ? File.ReadAllText(request.AzureDevOpsTokenFile).Trim()
                : Environment.GetEnvironmentVariable("AZURE_DEVOPS_TOKEN");

            if (!string.IsNullOrWhiteSpace(aiPrId) && !string.IsNullOrWhiteSpace(collectionUri) &&
                !string.IsNullOrWhiteSpace(project) && !string.IsNullOrWhiteSpace(repository) && !string.IsNullOrWhiteSpace(token))
            {
                target = new PullRequestTarget(collectionUri, project, repository, aiPrId,
                    token, request.AzureDevOpsTokenScheme ?? Environment.GetEnvironmentVariable("AZURE_DEVOPS_TOKEN_SCHEME") ?? "Basic");
            }
        }

        if (publishComment && target is null)
        {
            throw new InvalidOperationException("Publishing a comment requires a PR id, Azure DevOps URL/project/repository, and AZURE_DEVOPS_TOKEN or --azure-devops-token-file.");
        }

        var managedAzureReview = runAi && !aiLocal && !string.IsNullOrWhiteSpace(aiPrId) &&
            ManagedAiReview.CanReviewAzure(aiCommand);
        if (managedAzureReview && target is null)
        {
            throw new InvalidOperationException("Managed Azure PR review requires the Azure DevOps URL/project/repository and AZURE_DEVOPS_TOKEN or --azure-devops-token-file to pin the review iteration.");
        }

        using var httpClient = publishComment || managedAzureReview || request.AttachWorkItems ? new HttpClient() : null;
        var azure = httpClient is null ? null : new AzureDevOpsCommentPublisher(httpClient);
        if (azure is not null && target is not null)
        {
            revision = await azure.GetRevisionAsync(target, cancellationToken, requireActive: publishComment);
            if (publishComment || runRoslyn)
            {
                await EnsureReviewCheckoutAsync(repositoryRoot, revision, timeout, cancellationToken);
            }
        }

        var policyInfo = officialPolicy?.Info;
        if (policyInfo is not null && (aiLocal || revision is not null))
        {
            try
            {
                var scope = aiLocal
                    ? await ProjectAiScope.ReadLocalAsync(repositoryRoot, cancellationToken)
                    : await ProjectAiScope.ReadTargetAsync(httpClient!, target!, revision!, cancellationToken);
                if (scope is not null)
                {
                    aiExclusions = [.. scope.Exclusions, .. aiExclusions];
                    policyInfo = policyInfo with { ProjectScope = new(scope.Source, scope.Sha256, scope.Exclusions.Length) };
                }
                Console.Error.WriteLine(SummaryWriter.DescribePolicy(policyInfo));
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException
                or HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException ||
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                policyError = $"AI review stopped. Check {ProjectAiScope.FileName} " +
                    (aiLocal ? "in the working tree." : "and read access at the PR target commit.") +
                    (exception switch
                    {
                        InvalidDataException => $" {exception.Message}",
                        HttpRequestException { StatusCode: { } status } => $" Azure DevOps returned HTTP {(int)status}.",
                        System.Text.Json.JsonException => " Invalid JSON.",
                        ArgumentException => " Use literal repository-relative file or directory paths.",
                        _ => ""
                    });
            }
        }

        var configuredBase = string.IsNullOrWhiteSpace(diffBase)
            ? Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_DIFF_BASE") : diffBase;
        var pinnedStaticDiff = revision is { Common: not null } && string.IsNullOrWhiteSpace(changedFilesList) &&
            (string.IsNullOrWhiteSpace(configuredBase) || string.Equals(configuredBase.Trim(), revision.Common, StringComparison.OrdinalIgnoreCase));
        using var changedFiles = !runRoslyn || allFiles ? null : pinnedStaticDiff
            ? await ChangedFilesResolver.ResolvePullRequestAsync(repositoryRoot, revision!, timeout, cancellationToken)
            : await ChangedFilesResolver.ResolveAsync(repositoryRoot, changedFilesList, diffBase, timeout, cancellationToken);

        var aggregator = new DiagnosticAggregator();
        var sources = new List<IEnumerable<Diagnostic>>();
        var context = new AnalyzerContext(
            repositoryRoot,
            changedFiles?.Path,
            request.RoslynProject,
            aiCommand,
            aiPrId,
            aiConfig,
            timeout,
            aiLocal,
            MatchStaticFindings: runRoslyn || !string.IsNullOrWhiteSpace(roslynFindings),
            RequireVerifiedAiCoverage: publishComment || managedAzureReview,
            AzureDevOpsTarget: target,
            VerifiedRevision: revision,
            AiBundleCache: aiBundleCache is null ? null : Path.GetFullPath(aiBundleCache),
            AiExcludedPaths: aiExclusions,
            PreserveNativeRoslynReport: nativeRoslynOutput is not null);
        if (!string.IsNullOrWhiteSpace(roslynFindings))
        {
            sources.Add(aggregator.ReadRoslyn(File.ReadAllText(roslynFindings), repositoryRoot));
        }

        var runs = runRoslyn
            ? await new AnalyzerOrchestrator([new RoslynAnalyzerPlugin(new ProcessRunner(), aggregator)])
                .AnalyzeAsync(context, cancellationToken)
            : Array.Empty<AnalyzerRun>();
        var roslynRun = Array.FindIndex(runs, run => run.Tool == RoslynAnalyzerPlugin.ToolId);
        IReadOnlySet<string>? roslynSourceDifferences = null;
        if (revision is not null && roslynRun >= 0 && (publishComment || runs[roslynRun].Status == AnalyzerRunStatus.Complete))
        {
            roslynSourceDifferences = await ChangedFilesResolver.ReadPullRequestSourceDifferencesAsync(repositoryRoot, revision,
                timeout, cancellationToken);
            var verifiedScope = allFiles || pinnedStaticDiff;
            if (runs[roslynRun].Status == AnalyzerRunStatus.Complete &&
                (!verifiedScope || roslynSourceDifferences?.Count != 0))
            {
                var warning = !verifiedScope
                    ? "The static scan's file scope could not be verified against the pull request. Previous static findings remain open."
                    : "The static scan's checkout could not be verified against the pull request source tree. Previous static findings remain open.";
                runs[roslynRun] = runs[roslynRun] with { Status = AnalyzerRunStatus.Partial, Message = warning };
            }
        }

        if (runAi && policyError is null)
        {
            // Only a live, verified scan supplies model context. Imported findings still participate in the final merge.
            if (roslynRun >= 0 && runs[roslynRun].Status == AnalyzerRunStatus.Complete)
            {
                context = context with { RoslynFindings = runs[roslynRun].Findings };
            }
            var reviewer = new AiReviewAnalyzerPlugin(new ProcessRunner(), aggregator, officialPolicy, bedrockTokenFile,
                interactiveBedrockCredential);
            runs = [.. runs, .. await new AnalyzerOrchestrator([reviewer]).AnalyzeAsync(context, cancellationToken)];
        }
        else if (policyError is not null)
        {
            runs = [.. runs, new AnalyzerRun("ai-code-review", AnalyzerRunStatus.Failed, [], policyError)];
        }

        sources.AddRange(runs.Select(run => run.Findings));

        if (!string.IsNullOrWhiteSpace(aiReview))
        {
            sources.Add(aggregator.ReadAiReview(File.ReadAllText(aiReview), repositoryRoot));
        }

        var diagnostics = aggregator.Merge(sources.ToArray());
        if (output == ResolveOutputPath(repositoryRoot, ReviewRequest.DefaultSarif))
        {
            await LocalGitExclude.AddAsync(repositoryRoot, output, cancellationToken);
        }
        if (summaryOutput == ResolveOutputPath(repositoryRoot, ReviewRequest.DefaultSummary))
        {
            await LocalGitExclude.AddAsync(repositoryRoot, summaryOutput, cancellationToken);
            if (htmlOutput != summaryOutput)
            {
                await LocalGitExclude.AddAsync(repositoryRoot, htmlOutput!, cancellationToken);
            }
        }
        SarifWriter.Write(output, diagnostics, runs, policyInfo);
        if (nativeRoslynOutput is not null && roslynRun >= 0 && runs[roslynRun].NativeReport is { } nativeReport)
        {
            if (output == ResolveOutputPath(repositoryRoot, ReviewRequest.DefaultSarif))
            {
                await LocalGitExclude.AddAsync(repositoryRoot, nativeRoslynOutput, cancellationToken);
            }
            await File.WriteAllTextAsync(nativeRoslynOutput, nativeReport, cancellationToken);
            Console.Error.WriteLine($"Native Roslyn report: {nativeRoslynOutput}");
        }

        var reportContext = new ReviewReportContext(aiPrId, revision?.Source, revision?.Iteration,
            target is null ? null : AzureRepositoryUrl(target), AzureBuildArtifactsUrl(), request.FailOn, policyInfo);
        if (!string.IsNullOrWhiteSpace(summaryOutput))
        {
            SummaryWriter.Write(summaryOutput, diagnostics, summaryFormat, runs, reportContext);
            if (htmlOutput != summaryOutput)
            {
                SummaryWriter.Write(htmlOutput!, diagnostics, SummaryFormat.Html, runs, reportContext);
            }
        }
        Console.Error.Write(SummaryWriter.SerializeTerminal(diagnostics, runs, reportContext, htmlOutput, output));

        if (request.AttachWorkItems)
        {
            if (target is null || revision is null)
            {
                Console.Error.WriteLine("Could not identify the pull request for work item attachments.");
            }
            else
            {
                await new AzureDevOpsReportAttachments(httpClient!, Console.Error)
                    .AttachAsync(target, revision.Source, output, htmlOutput, cancellationToken);
            }
        }

        if (publishComment && target is not null && revision is not null)
        {
            await EnsureReviewCheckoutAsync(repositoryRoot, revision, timeout, cancellationToken);
            var complete = runs.Where(run => run.Status == AnalyzerRunStatus.Complete &&
                    (run.Tool != RoslynAnalyzerPlugin.ToolId || string.IsNullOrWhiteSpace(roslynFindings)) &&
                    (run.Tool != "ai-code-review" || string.IsNullOrWhiteSpace(aiReview)))
                .Select(run => run.Tool)
                .ToHashSet(StringComparer.Ordinal);
            var publishable = diagnostics;
            if (roslynRun >= 0 && roslynSourceDifferences?.Count != 0)
            {
                var roslynFindingsFromCheckout = runs[roslynRun].Findings;
                IEnumerable<Diagnostic> verifiedRoslyn = roslynSourceDifferences is null
                    ? []
                    : roslynFindingsFromCheckout.Where(finding => finding.Path is not null && !roslynSourceDifferences.Contains(finding.Path));
                // Filter before merging so a finding from a verified AI origin can still be published.
                publishable = aggregator.Merge(sources.Select(source =>
                    ReferenceEquals(source, roslynFindingsFromCheckout) ? verifiedRoslyn : source).ToArray());
            }
            await azure!.PublishAsync(target, revision, repositoryRoot, timeout, publishable, complete,
                changedLineFindings => SummaryWriter.SerializePullRequest(changedLineFindings, diagnostics, runs, reportContext),
                cancellationToken, runs.FirstOrDefault(run => run.Tool == "ai-code-review")?.Coverage?.ReviewedPaths);
        }

        return runs.Any(run => run.Status == AnalyzerRunStatus.Failed)
            ? ExecutionError
            : SummaryWriter.ReachesFailureThreshold(diagnostics, reportContext) ? 1 : 0;
    }

    private static Uri? AzureRepositoryUrl(PullRequestTarget target)
    {
        if (string.Equals(target.Repository, Environment.GetEnvironmentVariable("BUILD_REPOSITORY_ID"), StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(Environment.GetEnvironmentVariable("BUILD_REPOSITORY_URI"), UriKind.Absolute, out var repositoryUri) &&
            repositoryUri.Scheme is "http" or "https")
        {
            var link = new UriBuilder(repositoryUri) { UserName = "", Password = "", Query = "", Fragment = "" };
            if (ReviewReportContext.IsWebLink(link.Uri))
            {
                return link.Uri;
            }
        }

        return ToWebUri(
            $"{target.CollectionUrl.TrimEnd('/')}/{Uri.EscapeDataString(target.Project)}/_git/{Uri.EscapeDataString(target.Repository)}");
    }

    private static Uri? AzureBuildArtifactsUrl()
    {
        var collection = Environment.GetEnvironmentVariable("SYSTEM_COLLECTIONURI");
        var project = Environment.GetEnvironmentVariable("SYSTEM_TEAMPROJECT") ?? Environment.GetEnvironmentVariable("SYSTEM_TEAMPROJECTID");
        var buildId = Environment.GetEnvironmentVariable("BUILD_BUILDID");
        return string.IsNullOrWhiteSpace(collection) || string.IsNullOrWhiteSpace(project) ||
            !int.TryParse(buildId, out var id) || id <= 0
            ? null
            : ToWebUri($"{collection.TrimEnd('/')}/{Uri.EscapeDataString(project)}/_build/results?buildId={id}&view=artifacts");
    }

    private static Uri? ToWebUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && ReviewReportContext.IsWebLink(uri) ? uri : null;

    internal static TimeSpan ReadTimeout(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(seconds, 0, "--timeout-seconds");
        return TimeSpan.FromSeconds(seconds);
    }

    private static async Task EnsureReviewCheckoutAsync(
        string repositoryRoot, PullRequestRevision revision, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var git = new ProcessRunner();
        var head = await git.RunAsync("git", ["rev-parse", "HEAD"], repositoryRoot, timeout,
            cancellationToken: cancellationToken);
        if (head.ExitCode != 0 ||
            (head.StandardOutput.Trim() != revision.Source && head.StandardOutput.Trim() != revision.Merge))
        {
            throw new InvalidOperationException("The checkout does not match the current pull request source or merge commit.");
        }

        var tracked = await git.RunAsync("git", ["status", "--porcelain", "--untracked-files=no"], repositoryRoot, timeout,
            cancellationToken: cancellationToken);
        if (tracked.ExitCode != 0 || !string.IsNullOrWhiteSpace(tracked.StandardOutput))
        {
            throw new InvalidOperationException("Publishing requires a checkout without changes to tracked files.");
        }
    }

    internal static string? ResolveAiConfig(string repositoryRoot, string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return Path.GetFullPath(Path.IsPathRooted(configuredPath)
                ? configuredPath
                : Path.Combine(repositoryRoot, configuredPath));
        }

        var environmentPath = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_CONFIG");
        if (!string.IsNullOrWhiteSpace(environmentPath))
        {
            return Path.GetFullPath(Path.IsPathRooted(environmentPath)
                ? environmentPath
                : Path.Combine(repositoryRoot, environmentPath));
        }

        var candidates = new[]
        {
            Path.Combine(repositoryRoot, ".cmf-pr-analyzer", "ai-review.config.yaml"),
            Path.Combine(repositoryRoot, "config.yaml")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ResolveOutputPath(string repositoryRoot, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(repositoryRoot, path));

    private static string? ResolveOptionalOutputPath(string repositoryRoot, string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : ResolveOutputPath(repositoryRoot, path);
}
