namespace Cmf.Cli.Plugin.PrAnalyzer.Models;

public enum AnalyzerRunStatus
{
    Complete,
    Partial,
    Failed,
    Skipped
}

public sealed record AnalyzerCoverage(
    int Iteration, int ChangedFiles, int ReviewableFiles, int ReviewedFiles, int? SubmittedFiles = null,
    int? ExcludedFiles = null, int? FilesWithoutAdditions = null)
{
    internal IReadOnlySet<string>? ReviewedPaths { get; init; }

    internal bool IsComplete => ReviewedFiles == ReviewableFiles && (ReviewedPaths is null
        ? ReviewedFiles == ChangedFiles
        : (long)ReviewedFiles + ExcludedFiles + FilesWithoutAdditions == ChangedFiles);
}

public sealed record AnalyzerRun(
    string Tool, AnalyzerRunStatus Status, IReadOnlyCollection<Diagnostic> Findings,
    string? Message = null, AnalyzerCoverage? Coverage = null)
{
    internal string? NativeReport { get; init; }

    public string Describe()
    {
        var status = $"{Tool}: {Status}";
        if (Coverage is { } coverage)
        {
            var reviewable = coverage.ReviewableFiles < coverage.ChangedFiles ? $", {coverage.ReviewableFiles} reviewable" : "";
            var submitted = coverage.SubmittedFiles is { } count ? $", {count} submitted in full" : "";
            var exclusions = coverage.ExcludedFiles is > 0 ? $", {coverage.ExcludedFiles} excluded" : "";
            var noAdditions = coverage.FilesWithoutAdditions is > 0 ? $", {coverage.FilesWithoutAdditions} without additions" : "";
            status += $" ({coverage.ReviewedFiles}/{coverage.ChangedFiles} changed files reviewed{reviewable}{submitted}{exclusions}{noAdditions}, iteration {coverage.Iteration})";
        }

        return Message is null ? status : $"{status}. {Message}";
    }
}
