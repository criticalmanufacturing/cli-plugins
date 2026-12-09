using Cmf.Cli.Plugin.PrAnalyzer.Services;

namespace Cmf.Cli.Plugin.PrAnalyzer.Models;

public sealed record AnalyzerContext(
    string RepositoryRoot,
    string? ChangedFilesList,
    string? RoslynProject,
    string AiCommand,
    string? AiPrId,
    string? AiConfig,
    TimeSpan Timeout,
    bool AiLocal = false,
    bool MatchStaticFindings = false,
    bool RequireVerifiedAiCoverage = false,
    PullRequestTarget? AzureDevOpsTarget = null,
    PullRequestRevision? VerifiedRevision = null,
    string? AiBundleCache = null,
    IReadOnlyList<string>? AiExcludedPaths = null,
    bool PreserveNativeRoslynReport = false)
{
    internal IReadOnlyCollection<Diagnostic> RoslynFindings { get; init; } = [];
}
