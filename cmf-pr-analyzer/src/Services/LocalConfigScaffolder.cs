using System.Text;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public sealed class LocalConfigScaffolder
{
    private static readonly string[] Providers =
    [
        "openai",
        "gemini",
        "claude",
        "ollama",
        "azure_openai",
        "copilot",
        "bedrock"
    ];

    public async Task<string> CreateAsync(ScaffoldOptions options, CancellationToken cancellationToken = default)
    {
        var configPath = Path.GetFullPath(options.ConfigPath);
        if (File.Exists(configPath) && !options.Force)
        {
            throw new IOException($"Configuration already exists: {configPath}. Use --force to replace it.");
        }

        var provider = options.Provider ?? Prompt($"LLM provider ({string.Join(", ", Providers)})", "bedrock", Providers);
        if (!Providers.Contains(provider, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported provider '{provider}'. Valid providers: {string.Join(", ", Providers)}.");
        }

        var isBedrock = provider.Equals("bedrock", StringComparison.OrdinalIgnoreCase);
        var isOllama = provider.Equals("ollama", StringComparison.OrdinalIgnoreCase);
        var isAzureOpenAi = provider.Equals("azure_openai", StringComparison.OrdinalIgnoreCase);
        var apiKey = options.ApiKey ?? (isBedrock || isOllama ? "" : PromptSecret("Provider API key"));
        var apiBaseUrl = options.ApiBaseUrl ?? (isAzureOpenAi ? Prompt("Azure OpenAI base URL", required: true) : "");
        var ollamaBaseUrl = options.OllamaBaseUrl ?? (isOllama ? Prompt("Ollama base URL", "http://localhost:11434") : "");
        var bedrockRegion = options.BedrockRegion ?? (isBedrock
            ? Environment.GetEnvironmentVariable("AWS_REGION") ?? Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION") ?? "eu-west-1"
            : "");
        var bedrockProfile = options.BedrockProfile ?? (isBedrock
            ? Environment.GetEnvironmentVariable("AWS_PROFILE") ?? Environment.GetEnvironmentVariable("AWS_DEFAULT_PROFILE") ?? ""
            : "");
        var bedrockAccessKey = options.BedrockAccessKeyId ?? "";
        var bedrockSecretKey = options.BedrockSecretAccessKey ?? "";
        var bedrockSessionToken = options.BedrockSessionToken ?? "";
        var tfsUrl = options.TfsBaseUrl ?? (options.ConfigurePullRequest ? Prompt("Azure DevOps base URL", required: true) : "");
        var tfsCollection = options.TfsCollection ?? "DefaultCollection";
        var tfsProject = options.TfsProject ?? (options.ConfigurePullRequest ? Prompt("Azure DevOps project", required: true) : "");
        var tfsRepository = options.TfsRepository ?? (options.ConfigurePullRequest ? Prompt("Azure DevOps repository", required: true) : "");
        var tfsPat = options.TfsPat ?? (options.ConfigurePullRequest ? PromptSecret("Azure DevOps PAT") : "");
        var promptFile = options.PromptFile ?? "";
        var modelDefault = isBedrock && bedrockRegion == "eu-west-1" ? "eu.anthropic.claude-sonnet-5-5" : "";
        var model = options.Model ?? Prompt("Model", modelDefault, required: isOllama);

        await LocalGitExclude.AddAsync(options.RepositoryRoot, configPath, cancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        var yaml = BuildYaml(
            provider,
            model,
            apiKey,
            apiBaseUrl,
            ollamaBaseUrl,
            bedrockRegion,
            bedrockAccessKey,
            bedrockSecretKey,
            bedrockSessionToken,
            bedrockProfile,
            tfsUrl,
            tfsCollection,
            tfsProject,
            tfsRepository,
            tfsPat,
            promptFile);

        var temporaryPath = Path.Combine(Path.GetDirectoryName(configPath)!, $".ai-review-{Guid.NewGuid():N}.tmp");
        try
        {
            var streamOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var writer = new StreamWriter(temporaryPath, Encoding.UTF8, streamOptions))
            {
                await writer.WriteAsync(yaml.AsMemory(), cancellationToken);
            }

            File.Move(temporaryPath, configPath, overwrite: options.Force);
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        return configPath;
    }

    private static string BuildYaml(
        string provider,
        string model,
        string apiKey,
        string apiBaseUrl,
        string ollamaBaseUrl,
        string bedrockRegion,
        string bedrockAccessKey,
        string bedrockSecretKey,
        string bedrockSessionToken,
        string bedrockProfile,
        string tfsUrl,
        string tfsCollection,
        string tfsProject,
        string tfsRepository,
        string tfsPat,
        string promptFile)
    {
        var yaml = new StringBuilder();
        yaml.AppendLine("# Generated by cmf-pr-analyzer init. Keep this file private.");
        yaml.AppendLine("# This file follows the code-review-ai-cli config.yaml contract.");
        yaml.AppendLine("llm:");
        yaml.AppendLine($"  provider: {Yaml(provider)}");
        yaml.AppendLine($"  model: {Yaml(model)}");
        yaml.AppendLine($"  api_key: {Yaml(apiKey)}");
        yaml.AppendLine($"  api_base_url: {Yaml(apiBaseUrl)}");
        yaml.AppendLine("  max_tokens: 4096");
        yaml.AppendLine("  temperature: 0.3");
        yaml.AppendLine("bedrock:");
        yaml.AppendLine($"  region: {Yaml(bedrockRegion)}");
        yaml.AppendLine($"  access_key_id: {Yaml(bedrockAccessKey)}");
        yaml.AppendLine($"  secret_access_key: {Yaml(bedrockSecretKey)}");
        yaml.AppendLine($"  session_token: {Yaml(bedrockSessionToken)}");
        yaml.AppendLine($"  profile: {Yaml(bedrockProfile)}");
        yaml.AppendLine("ollama:");
        yaml.AppendLine($"  base_url: {Yaml(ollamaBaseUrl)}");
        yaml.AppendLine("tfs:");
        yaml.AppendLine($"  base_url: {Yaml(tfsUrl)}");
        yaml.AppendLine($"  collection: {Yaml(tfsCollection)}");
        yaml.AppendLine($"  project: {Yaml(tfsProject)}");
        yaml.AppendLine($"  repository: {Yaml(tfsRepository)}");
        yaml.AppendLine($"  pat: {Yaml(tfsPat)}");
        yaml.AppendLine("  verify_ssl: true");
        yaml.AppendLine("review:");
        yaml.AppendLine("  verbosity: detailed");
        yaml.AppendLine("  scope: diff_only");
        yaml.AppendLine($"  custom_prompt_file: {Yaml(promptFile)}");
        yaml.AppendLine("  max_files_per_bundle: 5");
        yaml.AppendLine("  max_diff_lines: 2000");
        yaml.AppendLine("  file_extensions_filter: []");
        yaml.AppendLine("""  excluded_paths: [".cmf-pr-analyzer/"]""");
        yaml.AppendLine("pr:");
        yaml.AppendLine("  auto_post_comments: false");
        yaml.AppendLine("  dry_run: true");
        yaml.AppendLine("  comment_mode: general");
        yaml.AppendLine("output:");
        yaml.AppendLine("  format: json");
        yaml.AppendLine("  color: false");
        return yaml.ToString();
    }

    private static string Prompt(string label, string defaultValue = "", string[]? choices = null, bool required = false)
    {
        while (true)
        {
            var suffix = string.IsNullOrEmpty(defaultValue) ? "" : $" [{defaultValue}]";
            Console.Write($"{label}{suffix}: ");
            var value = Console.IsInputRedirected ? defaultValue : Console.ReadLine()?.Trim()
                ?? throw new InvalidOperationException("The terminal input ended before setup was complete.");
            value = string.IsNullOrEmpty(value) ? defaultValue : value;
            if ((!required || value.Length > 0) && (choices is null || choices.Contains(value, StringComparer.OrdinalIgnoreCase)))
            {
                return value;
            }

            var message = choices is null ? $"{label} is required." : $"Choose {string.Join(", ", choices)}.";
            if (Console.IsInputRedirected)
            {
                throw new InvalidOperationException($"{message} Supply the corresponding init option when running non-interactively.");
            }

            Console.WriteLine(message);
        }
    }

    internal static string PromptSecret(string label)
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException($"{label} is required. Run init in an interactive terminal or supply an existing config.");
        }

        Console.Write($"{label}: ");
        var builder = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                if (builder.Length > 0)
                {
                    return builder.ToString();
                }

                Console.WriteLine("A value is required.");
                Console.Write($"{label}: ");
                continue;
            }

            if (key.Key == ConsoleKey.Backspace && builder.Length > 0)
            {
                builder.Length--;
                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                builder.Append(key.KeyChar);
            }
        }
    }

    private static string Yaml(string value) => $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n")}\"";

}

internal static class LocalGitExclude
{
    public static async Task AddAsync(string repositoryRoot, string path, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(repositoryRoot))
        {
            return;
        }

        var git = new ProcessRunner();
        var timeout = TimeSpan.FromSeconds(15);
        var result = await git.RunAsync("git",
            ["rev-parse", "--path-format=absolute", "--show-toplevel", "--git-path", "info/exclude"],
            repositoryRoot, timeout, cancellationToken: cancellationToken);
        if (result.ExitCode != 0)
        {
            return;
        }

        var paths = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (paths.Length != 2)
        {
            throw new IOException("Could not locate this repository's local Git exclude file.");
        }

        var gitRoot = paths[0];
        var relativePath = Path.GetRelativePath(gitRoot, path).Replace('\\', '/');
        if (Path.IsPathRooted(relativePath) || relativePath.StartsWith("../", StringComparison.Ordinal))
        {
            return;
        }

        var tracked = await git.RunAsync("git", ["ls-files", "-z", "--", $":(literal){relativePath}"],
            gitRoot, timeout, cancellationToken: cancellationToken);
        if (tracked.ExitCode != 0 || tracked.StandardOutput.Length > 0)
        {
            throw new IOException($"Choose an untracked path for the local file '{relativePath}'.");
        }

        var excludePath = paths[1];
        var exclusion = relativePath.StartsWith(".cmf-pr-analyzer/", StringComparison.Ordinal)
            ? ".cmf-pr-analyzer/"
            : relativePath;
        var pattern = "/" + exclusion.Replace("[", "\\[").Replace("]", "\\]").Replace("*", "\\*").Replace("?", "\\?");
        if (!File.Exists(excludePath) || !File.ReadLines(excludePath).Contains(pattern, StringComparer.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(excludePath)!);
            await File.AppendAllTextAsync(excludePath, $"{Environment.NewLine}{pattern}{Environment.NewLine}", cancellationToken);
        }
    }
}

public sealed record ScaffoldOptions(
    string RepositoryRoot,
    string ConfigPath,
    string? Provider,
    string? Model,
    string? ApiKey,
    string? ApiBaseUrl,
    string? OllamaBaseUrl,
    string? BedrockRegion,
    string? BedrockAccessKeyId,
    string? BedrockSecretAccessKey,
    string? BedrockSessionToken,
    string? BedrockProfile,
    string? TfsBaseUrl,
    string? TfsCollection,
    string? TfsProject,
    string? TfsRepository,
    string? TfsPat,
    string? PromptFile,
    bool Force,
    bool ConfigurePullRequest = false);
