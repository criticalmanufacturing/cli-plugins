using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using Cmf.Cli.Plugin.PrAnalyzer.Commands;
using Cmf.Cli.Plugin.PrAnalyzer.Services;

const int executionError = ReviewRunner.ExecutionError;
string? interactiveBedrockCredential = null;

var prepareAiCommand = new Command("prepare-ai", "Install or verify the cached Python AI reviewer.");
var prepareTimeoutOption = new Option<int>("--timeout-seconds", () => 600);
prepareAiCommand.AddOption(prepareTimeoutOption);
prepareAiCommand.SetHandler(async (InvocationContext invocationContext) =>
{
    var timeout = ReviewRunner.ReadTimeout(invocationContext.ParseResult.GetValueForOption(prepareTimeoutOption));
    var executable = await ManagedAiReview.PrepareAsync(
        timeout, new ProcessRunner(), invocationContext.GetCancellationToken());
    Console.WriteLine($"AI reviewer ready: {executable}");
});

var policyInfoCommand = new Command("policy-info", "Show the latest central CMF AI review policy.");
policyInfoCommand.SetHandler(async (InvocationContext invocationContext) =>
{
    var resolved = await OfficialAiPolicy.LoadAsync(Environment.GetEnvironmentVariable(OfficialAiPolicy.FetcherVariable),
        TimeSpan.FromSeconds(60), invocationContext.GetCancellationToken());
    var policy = resolved.Info;
    Console.WriteLine($"Central CMF policy {policy.PackageVersion} ({policy.Version})");
    Console.WriteLine($"Model: {policy.Model} ({policy.Region})");
    Console.WriteLine($"Prompt SHA-256: {policy.PromptSha256}");
});

var rootCommand = new RootCommand("CMF pull request analysis orchestrator.");
rootCommand.AddCommand(AnalyzeCommand.Create(() => interactiveBedrockCredential));
rootCommand.AddCommand(PreviewAiScopeCommand.Create());
rootCommand.AddCommand(InitCommand.Create());
rootCommand.AddCommand(prepareAiCommand);
rootCommand.AddCommand(policyInfoCommand);
var parser = new CommandLineBuilder(rootCommand)
    .UseVersionOption()
    .UseHelp()
    .UseParseDirective()
    .UseSuggestDirective()
    .RegisterWithDotnetSuggest()
    .UseTypoCorrections()
    .UseParseErrorReporting(executionError)
    .UseExceptionHandler((exception, context) =>
    {
        Console.Error.WriteLine(exception.Message);
        context.ExitCode = executionError;
    }, executionError)
    .CancelOnProcessTermination()
    .Build();
if (args.Length == 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected)
{
    var selection = TerminalMenu.ReadSelection(Console.In, Console.Out);
    if (selection.Length == 0)
    {
        return 0;
    }

    var directory = Directory.GetCurrentDirectory();
    var gitRoot = await new ProcessRunner().RunAsync("git", ["rev-parse", "--show-toplevel"],
        directory, TimeSpan.FromSeconds(15));
    if (gitRoot.ExitCode != 0)
    {
        Console.Error.WriteLine("Could not open the Git checkout. Run the menu from a Git repository.");
        if (!string.IsNullOrWhiteSpace(gitRoot.StandardError))
        {
            Console.Error.WriteLine(gitRoot.StandardError.Trim());
        }
        return executionError;
    }

    var repositoryRoot = gitRoot.StandardOutput.Trim();
    var hasOfficialPolicy = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OfficialAiPolicy.FetcherVariable));
    if (selection.Contains("--run-ai") && hasOfficialPolicy &&
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OfficialAiPolicy.CredentialFileVariable)) &&
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OfficialAiPolicy.CredentialVariable)))
    {
        interactiveBedrockCredential = LocalConfigScaffolder.PromptSecret("Amazon Bedrock API key");
    }
    if (selection.Contains("--run-ai") && !hasOfficialPolicy && ReviewRunner.ResolveAiConfig(repositoryRoot, null) is null)
    {
        Console.WriteLine("AI review needs a local configuration.");
        var setupExitCode = await parser.InvokeAsync(["init", "--repository-root", repositoryRoot]);
        if (setupExitCode != 0)
        {
            return setupExitCode;
        }
    }

    return await parser.InvokeAsync([..selection, "--repository-root", repositoryRoot]);
}

return await parser.InvokeAsync(args.Length == 0 ? ["--help"] : args);
