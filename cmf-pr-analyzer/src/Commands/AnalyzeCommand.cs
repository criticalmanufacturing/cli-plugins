using System.CommandLine;
using System.CommandLine.Invocation;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;
using Cmf.Cli.Plugin.PrAnalyzer.Services;

namespace Cmf.Cli.Plugin.PrAnalyzer.Commands;

internal static class AnalyzeCommand
{
    internal static Command Create(Func<string?> readInteractiveCredential)
    {
        var repositoryRootOption = new Option<string>("--repository-root", () => Directory.GetCurrentDirectory());
        var roslynFindingsOption = new Option<string?>("--roslyn-findings");
        var aiReviewOption = new Option<string?>("--ai-review");
        var outputOption = new Option<string>("--output", () => ReviewRequest.DefaultSarif);
        var runRoslynOption = new Option<bool>("--run-roslyn");
        var changedFilesOption = new Option<string?>("--changed-files-list");
        var diffBaseOption = new Option<string?>("--diff-base", "Git ref to compare with when discovering changed files.");
        var allFilesOption = new Option<bool>("--all-files", "Run Roslyn over all discovered files instead of the current diff.");
        var roslynProjectOption = new Option<string?>("--roslyn-project");
        var runAiOption = new Option<bool>("--run-ai");
        var aiLocalOption = new Option<bool>("--ai-local", "Review local Git changes instead of a pull request.");
        var aiCommandOption = new Option<string>("--ai-command", () => "ai-review");
        var aiConfigOption = new Option<string?>("--ai-config");
        var officialPolicyOption = new Option<bool>("--official-policy", "Require the latest central CMF review policy.");
        var bedrockTokenFileOption = new Option<string?>("--bedrock-token-file", "Read the Bedrock API key from a file.");
        var aiBundleCacheOption = new Option<string?>("--ai-bundle-cache", "Reuse successful AI bundles from this directory when rerunning an Azure PR dry-run.");
        var aiExcludeOption = new Option<string[]>("--ai-exclude", () => [],
            "Exclude a file name or repository-relative path from AI review. Add a trailing slash for directories. Repeat for multiple exclusions.");
        var summaryOutputOption = new Option<string?>("--summary-output", () => ReviewRequest.DefaultSummary);
        var summaryFormatOption = new Option<SummaryFormat>("--summary-format", () => SummaryFormat.Markdown);
        var publishCommentOption = new Option<bool>("--publish-comment");
        var attachWorkItemsOption = new Option<bool>("--attach-work-items", "Attach SARIF and HTML to work items linked to the PR.");
        var pullRequestIdOption = new Option<string?>("--pr-id");
        pullRequestIdOption.AddAlias("--ai-pr-id");
        var azureDevOpsUrlOption = new Option<string?>("--azure-devops-url");
        var azureDevOpsProjectOption = new Option<string?>("--azure-devops-project");
        var azureDevOpsRepositoryOption = new Option<string?>("--azure-devops-repository");
        var azureDevOpsTokenFileOption = new Option<string?>("--azure-devops-token-file");
        var azureDevOpsTokenSchemeOption = new Option<string?>("--azure-devops-token-scheme");
        var failOnOption = new Option<DiagnosticLevel?>("--fail-on", "Exit 1 when a finding meets this severity threshold.");
        var timeoutOption = new Option<int>("--timeout-seconds", () => 600);

        var analyzeCommand = new Command("analyze", "Aggregate review findings and write SARIF.");
        analyzeCommand.AddOption(repositoryRootOption);
        analyzeCommand.AddOption(roslynFindingsOption);
        analyzeCommand.AddOption(aiReviewOption);
        analyzeCommand.AddOption(outputOption);
        analyzeCommand.AddOption(runRoslynOption);
        analyzeCommand.AddOption(changedFilesOption);
        analyzeCommand.AddOption(diffBaseOption);
        analyzeCommand.AddOption(allFilesOption);
        analyzeCommand.AddOption(roslynProjectOption);
        analyzeCommand.AddOption(runAiOption);
        analyzeCommand.AddOption(aiLocalOption);
        analyzeCommand.AddOption(aiCommandOption);
        analyzeCommand.AddOption(aiConfigOption);
        analyzeCommand.AddOption(officialPolicyOption);
        analyzeCommand.AddOption(bedrockTokenFileOption);
        analyzeCommand.AddOption(aiBundleCacheOption);
        analyzeCommand.AddOption(aiExcludeOption);
        analyzeCommand.AddOption(summaryOutputOption);
        analyzeCommand.AddOption(summaryFormatOption);
        analyzeCommand.AddOption(publishCommentOption);
        analyzeCommand.AddOption(attachWorkItemsOption);
        analyzeCommand.AddOption(pullRequestIdOption);
        analyzeCommand.AddOption(azureDevOpsUrlOption);
        analyzeCommand.AddOption(azureDevOpsProjectOption);
        analyzeCommand.AddOption(azureDevOpsRepositoryOption);
        analyzeCommand.AddOption(azureDevOpsTokenFileOption);
        analyzeCommand.AddOption(azureDevOpsTokenSchemeOption);
        analyzeCommand.AddOption(failOnOption);
        analyzeCommand.AddOption(timeoutOption);

        analyzeCommand.SetHandler(async (InvocationContext invocationContext) =>
        {
            var parseResult = invocationContext.ParseResult;
            var request = new ReviewRequest
            {
                RepositoryRoot = parseResult.GetValueForOption(repositoryRootOption)!,
                RoslynFindings = parseResult.GetValueForOption(roslynFindingsOption),
                AiReview = parseResult.GetValueForOption(aiReviewOption),
                Output = parseResult.GetValueForOption(outputOption)!,
                RunRoslyn = parseResult.GetValueForOption(runRoslynOption),
                ChangedFilesList = parseResult.GetValueForOption(changedFilesOption),
                DiffBase = parseResult.GetValueForOption(diffBaseOption),
                AllFiles = parseResult.GetValueForOption(allFilesOption),
                RoslynProject = parseResult.GetValueForOption(roslynProjectOption),
                RunAi = parseResult.GetValueForOption(runAiOption),
                AiLocal = parseResult.GetValueForOption(aiLocalOption),
                AiCommand = parseResult.GetValueForOption(aiCommandOption)!,
                AiConfigOverride = parseResult.GetValueForOption(aiConfigOption),
                RequireOfficialPolicy = parseResult.GetValueForOption(officialPolicyOption),
                BedrockTokenFile = parseResult.GetValueForOption(bedrockTokenFileOption),
                AiBundleCache = parseResult.GetValueForOption(aiBundleCacheOption),
                AiExclusions = parseResult.GetValueForOption(aiExcludeOption)!,
                SummaryOutput = parseResult.GetValueForOption(summaryOutputOption),
                SummaryFormat = parseResult.GetValueForOption(summaryFormatOption),
                PublishComment = parseResult.GetValueForOption(publishCommentOption),
                AttachWorkItems = parseResult.GetValueForOption(attachWorkItemsOption),
                PullRequestId = parseResult.GetValueForOption(pullRequestIdOption),
                AzureDevOpsUrl = parseResult.GetValueForOption(azureDevOpsUrlOption),
                AzureDevOpsProject = parseResult.GetValueForOption(azureDevOpsProjectOption),
                AzureDevOpsRepository = parseResult.GetValueForOption(azureDevOpsRepositoryOption),
                AzureDevOpsTokenFile = parseResult.GetValueForOption(azureDevOpsTokenFileOption),
                AzureDevOpsTokenScheme = parseResult.GetValueForOption(azureDevOpsTokenSchemeOption),
                FailOn = parseResult.GetValueForOption(failOnOption),
                TimeoutSeconds = parseResult.GetValueForOption(timeoutOption),
            };
            invocationContext.ExitCode = await ReviewRunner.RunAsync(request, readInteractiveCredential(),
                invocationContext.GetCancellationToken());
        });
        return analyzeCommand;
    }
}
