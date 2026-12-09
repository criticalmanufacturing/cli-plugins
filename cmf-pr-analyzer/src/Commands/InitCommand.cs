using System.CommandLine;
using System.CommandLine.Invocation;
using Cmf.Cli.Plugin.PrAnalyzer.Services;

namespace Cmf.Cli.Plugin.PrAnalyzer.Commands;

internal static class InitCommand
{
    internal static Command Create()
    {
        var initCommand = new Command("init", "Create a local AI review configuration.");
        var initRepositoryRootOption = new Option<string>("--repository-root", () => Directory.GetCurrentDirectory());
        var initConfigPathOption = new Option<string>("--config-path", () => ".cmf-pr-analyzer/ai-review.config.yaml");
        var initProviderOption = new Option<string?>("--provider");
        var initModelOption = new Option<string?>("--model");
        var initApiKeyOption = new Option<string?>("--api-key");
        var initApiBaseUrlOption = new Option<string?>("--api-base-url");
        var initOllamaBaseUrlOption = new Option<string?>("--ollama-base-url");
        var initBedrockRegionOption = new Option<string?>("--bedrock-region");
        var initBedrockAccessKeyOption = new Option<string?>("--bedrock-access-key-id");
        var initBedrockSecretKeyOption = new Option<string?>("--bedrock-secret-access-key");
        var initBedrockSessionTokenOption = new Option<string?>("--bedrock-session-token");
        var initBedrockProfileOption = new Option<string?>("--bedrock-profile");
        var initTfsUrlOption = new Option<string?>("--tfs-base-url");
        var initTfsCollectionOption = new Option<string?>("--tfs-collection");
        var initTfsProjectOption = new Option<string?>("--tfs-project");
        var initTfsRepositoryOption = new Option<string?>("--tfs-repository");
        var initTfsPatOption = new Option<string?>("--tfs-pat");
        var initPromptFileOption = new Option<string?>("--prompt-file");
        var initForceOption = new Option<bool>("--force");
        var initPullRequestOption = new Option<bool>("--pull-request", "Also configure Azure DevOps access for PR reviews.");

        foreach (var option in new Option[]
        {
            initRepositoryRootOption,
            initConfigPathOption,
            initProviderOption,
            initModelOption,
            initApiKeyOption,
            initApiBaseUrlOption,
            initOllamaBaseUrlOption,
            initBedrockRegionOption,
            initBedrockAccessKeyOption,
            initBedrockSecretKeyOption,
            initBedrockSessionTokenOption,
            initBedrockProfileOption,
            initTfsUrlOption,
            initTfsCollectionOption,
            initTfsProjectOption,
            initTfsRepositoryOption,
            initTfsPatOption,
            initPromptFileOption,
            initForceOption,
            initPullRequestOption
        })
        {
            initCommand.AddOption(option);
        }

        initCommand.SetHandler(async (InvocationContext invocationContext) =>
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OfficialAiPolicy.FetcherVariable)))
            {
                Console.WriteLine($"The central CMF policy supplies the prompt and model. Set {OfficialAiPolicy.CredentialVariable} or enter a Bedrock key in the terminal menu.");
                return;
            }
            var parseResult = invocationContext.ParseResult;
            var repositoryRoot = Path.GetFullPath(parseResult.GetValueForOption(initRepositoryRootOption)!);
            var configPath = parseResult.GetValueForOption(initConfigPathOption)!;
            var resolvedConfigPath = Path.IsPathRooted(configPath) ? configPath : Path.Combine(repositoryRoot, configPath);
            var createdPath = await new LocalConfigScaffolder().CreateAsync(new ScaffoldOptions(
                repositoryRoot,
                resolvedConfigPath,
                parseResult.GetValueForOption(initProviderOption),
                parseResult.GetValueForOption(initModelOption),
                parseResult.GetValueForOption(initApiKeyOption),
                parseResult.GetValueForOption(initApiBaseUrlOption),
                parseResult.GetValueForOption(initOllamaBaseUrlOption),
                parseResult.GetValueForOption(initBedrockRegionOption),
                parseResult.GetValueForOption(initBedrockAccessKeyOption),
                parseResult.GetValueForOption(initBedrockSecretKeyOption),
                parseResult.GetValueForOption(initBedrockSessionTokenOption),
                parseResult.GetValueForOption(initBedrockProfileOption),
                parseResult.GetValueForOption(initTfsUrlOption),
                parseResult.GetValueForOption(initTfsCollectionOption),
                parseResult.GetValueForOption(initTfsProjectOption),
                parseResult.GetValueForOption(initTfsRepositoryOption),
                parseResult.GetValueForOption(initTfsPatOption),
                parseResult.GetValueForOption(initPromptFileOption),
                parseResult.GetValueForOption(initForceOption),
                parseResult.GetValueForOption(initPullRequestOption)), invocationContext.GetCancellationToken());
            Console.WriteLine($"Created local AI review configuration: {createdPath}");
            Console.WriteLine("The configuration will be discovered automatically when analyzing this repository.");
            Console.WriteLine("Use --ai-config only when you need to override it.");
        });
        return initCommand;
    }
}
