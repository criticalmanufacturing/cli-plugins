using Cmf.Cli.Plugin.PrAnalyzer.Serialization;

namespace Cmf.Cli.Plugin.PrAnalyzer.Models;

internal sealed class ReviewRequest
{
    internal const string DefaultSarif = ".cmf-pr-analyzer/results.sarif";
    internal const string DefaultSummary = ".cmf-pr-analyzer/results.md";

    public required string RepositoryRoot { get; init; }
    public string? RoslynFindings { get; init; }
    public string? AiReview { get; init; }
    public required string Output { get; init; }
    public bool RunRoslyn { get; init; }
    public string? ChangedFilesList { get; init; }
    public string? DiffBase { get; init; }
    public bool AllFiles { get; init; }
    public string? RoslynProject { get; init; }
    public bool RunAi { get; init; }
    public bool AiLocal { get; init; }
    public required string AiCommand { get; init; }
    public string? AiConfigOverride { get; init; }
    public bool RequireOfficialPolicy { get; init; }
    public string? BedrockTokenFile { get; init; }
    public string? AiBundleCache { get; init; }
    public required string[] AiExclusions { get; init; }
    public string? SummaryOutput { get; init; }
    public SummaryFormat SummaryFormat { get; init; }
    public bool PublishComment { get; init; }
    public bool AttachWorkItems { get; init; }
    public string? PullRequestId { get; init; }
    public string? AzureDevOpsUrl { get; init; }
    public string? AzureDevOpsProject { get; init; }
    public string? AzureDevOpsRepository { get; init; }
    public string? AzureDevOpsTokenFile { get; init; }
    public string? AzureDevOpsTokenScheme { get; init; }
    public DiagnosticLevel? FailOn { get; init; }
    public int TimeoutSeconds { get; init; }
}
