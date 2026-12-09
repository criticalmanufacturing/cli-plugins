using System.Text.Json;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Services;

namespace Cmf.Cli.Plugin.PrAnalyzer.Plugins;

public sealed class RoslynAnalyzerPlugin(ProcessRunner processRunner, DiagnosticAggregator aggregator) : IAnalyzerPlugin
{
    internal const string ToolId = "cmf-codereview";

    public string Id => ToolId;

    public async Task<AnalyzerRun> AnalyzeAsync(
        AnalyzerContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.ChangedFilesList is { } changedFiles &&
            !File.ReadLines(changedFiles).Any(file => Path.GetExtension(file.Trim())
                .Equals(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Skipped, [], "No C# files changed.");
        }

        var executable = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_ROSLYN_EXECUTABLE") ?? "cmf-codereview";
        var arguments = new List<string> { "scan", "--repository-root", context.RepositoryRoot };
        string? roslynProject = null;
        if (!string.IsNullOrWhiteSpace(context.RoslynProject))
        {
            roslynProject = Path.GetFullPath(context.RoslynProject);
            executable = "dotnet";
            arguments = new List<string>
            {
                "run",
                "--project",
                roslynProject,
                "--configuration",
                "Release",
                "--no-build",
                "--",
                "scan",
                "--repository-root",
                context.RepositoryRoot
            };
        }

        if (!string.IsNullOrWhiteSpace(context.ChangedFilesList))
        {
            arguments.AddRange(["--changed-files-list", context.ChangedFilesList]);
        }

        if (context.PreserveNativeRoslynReport && roslynProject is null &&
            Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_ROSLYN_ENRICHED_OUTPUT") == "1")
        {
            arguments.Add("--include-action-group-summary");
        }

        if (roslynProject is null && Path.IsPathFullyQualified(executable) && !File.Exists(executable))
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                "The static scanner executable is missing. Reinstall @criticalmanufacturing/pr-analyzer or supply --roslyn-project.");
        }

        var scannerWorkingDirectory = roslynProject is not null
            ? Path.GetDirectoryName(roslynProject)!
            : AppContext.BaseDirectory;
        var result = await processRunner.RunAsync(
            executable,
            arguments,
            scannerWorkingDirectory,
            context.Timeout,
            new Dictionary<string, string?>
            {
                [OfficialAiPolicy.CredentialVariable] = null
            },
            cancellationToken: cancellationToken);
        if (result.ExitCode != 0)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                $"The scanner exited with code {result.ExitCode}. Run cmf-codereview scan for details.");
        }

        AnalyzerRun run;
        try
        {
            var report = aggregator.ReadRoslynOutput(result.StandardOutput, context.RepositoryRoot);
            run = new AnalyzerRun(Id, report.Status ?? AnalyzerRunStatus.Complete, report.Findings, report.Message)
            {
                NativeReport = context.PreserveNativeRoslynReport ? result.StandardOutput : null
            };
            if (report.Status is not null)
            {
                return run;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return new AnalyzerRun(Id, AnalyzerRunStatus.Failed, [],
                "The scanner returned invalid findings JSON. Run cmf-codereview scan for details.");
        }

        if (result.StandardError.Contains("warning: no entity types could be resolved by reflection", StringComparison.Ordinal))
        {
            return run with
            {
                Status = AnalyzerRunStatus.Partial,
                Message = "The scanner could not load entity types. Restore the repository to enable entity-aware rules."
            };
        }

        if (result.StandardError.Split('\n').Any(line => line.TrimStart().StartsWith("warning:", StringComparison.OrdinalIgnoreCase)))
        {
            return run with
            {
                Status = AnalyzerRunStatus.Partial,
                Message = "The scanner reported warnings that may affect coverage. Run cmf-codereview scan for details."
            };
        }

        return run;
    }
}
