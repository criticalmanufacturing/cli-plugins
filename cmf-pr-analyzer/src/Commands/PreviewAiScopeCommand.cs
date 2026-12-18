using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text.Json;
using Cmf.Cli.Plugin.PrAnalyzer.Services;

namespace Cmf.Cli.Plugin.PrAnalyzer.Commands;

internal static class PreviewAiScopeCommand
{
    internal static Command Create()
    {
        var root = new Option<string>("--repository-root", () => Directory.GetCurrentDirectory());
        var list = new Option<string?>("--changed-files-list", "Read one repository-relative path per line instead of Git.");
        var diffBase = new Option<string?>("--diff-base", "Include branch changes since this base.");
        var command = new Command("preview-ai-scope", "Check local AI path rules without calling the model.")
        {
            root, list, diffBase
        };
        command.SetHandler(async (InvocationContext context) =>
        {
            var cancellation = context.GetCancellationToken();
            var timeout = TimeSpan.FromSeconds(60);
            var directory = Path.GetFullPath(context.ParseResult.GetValueForOption(root)!);
            var adapter = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_AZURE_ADAPTER");
            if (string.IsNullOrEmpty(adapter))
            {
                throw new InvalidOperationException("Run preview-ai-scope from the CMF npm installation.");
            }
            var scope = await ProjectAiScope.ReadLocalAsync(directory, cancellation);
            var policy = await OfficialAiPolicy.LoadAsync(Environment.GetEnvironmentVariable(OfficialAiPolicy.FetcherVariable),
                timeout, cancellation);
            using var files = await ChangedFilesResolver.ResolveAsync(directory, context.ParseResult.GetValueForOption(list),
                context.ParseResult.GetValueForOption(diffBase), timeout, cancellation);
            var python = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_PYTHON");
            if (!File.Exists(python))
            {
                python = OperatingSystem.IsWindows() ? "python" : "python3";
            }
            var script = Path.Combine(Path.GetDirectoryName(adapter)!, "review_scope.py");
            var result = await new ProcessRunner().RunAsync(python, ["-I", "-X", "utf8", script, files.Path],
                directory, timeout, new Dictionary<string, string?>
                {
                    ["CMF_PR_AI_EXCLUDE_PATHS"] = JsonSerializer.Serialize(policy.ExcludedPaths),
                    ["CMF_PR_AI_PROJECT_EXCLUSIONS"] = JsonSerializer.Serialize(scope?.Exclusions ?? []),
                    [OfficialAiPolicy.CredentialVariable] = null,
                    [OfficialAiPolicy.CredentialFileVariable] = null,
                    ["AZURE_DEVOPS_TOKEN"] = null,
                    ["SYSTEM_ACCESSTOKEN"] = null
                }, cancellation);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException("Could not preview AI paths. Check the Python installation and UTF-8 path list.");
            }
            Console.Write(result.StandardOutput);
        });
        return command;
    }
}
