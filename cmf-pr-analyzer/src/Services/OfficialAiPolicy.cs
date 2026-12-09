using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public sealed class OfficialAiPolicy
{
    internal const string FetcherVariable = "CMF_PR_ANALYZER_POLICY_FETCHER";
    internal const string CredentialVariable = "AWS_BEARER_TOKEN_BEDROCK";
    internal const string CredentialFileVariable = "CMF_PR_ANALYZER_BEDROCK_TOKEN_FILE";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Settings settings;
    private readonly byte[] prompt;

    private OfficialAiPolicy(Settings settings, byte[] prompt, string packageVersion)
    {
        this.settings = settings;
        this.prompt = prompt;
        Info = new OfficialAiPolicyInfo(settings.Version, settings.Model, settings.Region,
            Convert.ToHexString(SHA256.HashData(prompt)).ToLowerInvariant(), packageVersion);
    }

    public OfficialAiPolicyInfo Info { get; }
    public IReadOnlyList<string> ExcludedPaths => settings.ExcludedPaths ?? [];
    public IReadOnlyDictionary<string, string>? DomainNotes => settings.DomainNotes;
    internal bool ActionableFindingsOnly => settings.ActionableFindingsOnly;

    public static async Task<OfficialAiPolicy> LoadAsync(string? fetcher, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fetcher) || !Path.IsPathFullyQualified(fetcher) || !File.Exists(fetcher))
        {
            throw new InvalidOperationException("Run the CMF npm installation to fetch the latest central AI policy.");
        }
        Console.Error.WriteLine("Fetching the latest CMF review policy...");
        var result = await new ProcessRunner().RunAsync("node", [fetcher], Path.GetDirectoryName(fetcher)!, timeout,
            new Dictionary<string, string?>
            {
                ["AZURE_DEVOPS_TOKEN"] = null,
                ["SYSTEM_ACCESSTOKEN"] = null,
                ["CMF_PR_AI_TOKEN"] = null,
                [CredentialVariable] = null
            }, cancellationToken);
        if (result.ExitCode != 0)
        {
            var reason = result.StandardError.Trim() switch
            {
                "E401" or "E403" => "Authenticate to the configured CMF npm feed.",
                "E404" or "ETARGET" => "The configured CMF npm feed does not have a latest policy release.",
                "MALFORMED_PACKAGE" => "The central policy package has missing or invalid settings or prompt data.",
                _ => "Check access to the configured CMF npm feed."
            };
            throw new InvalidOperationException($"Could not load the latest CMF review policy. {reason}");
        }
        PolicyPackage? package;
        try
        {
            package = JsonSerializer.Deserialize<PolicyPackage>(result.StandardOutput, JsonOptions);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The central AI policy package contains invalid settings or prompt data.");
        }

        var settings = package?.Settings;
        if (package is null || string.IsNullOrWhiteSpace(package.PackageVersion) || package.Prompt is not { Length: > 0 } ||
            settings is null || settings.Provider != "bedrock" ||
            string.IsNullOrWhiteSpace(settings.Version) || string.IsNullOrWhiteSpace(settings.Model) ||
            string.IsNullOrWhiteSpace(settings.Region) || string.IsNullOrWhiteSpace(settings.Verbosity) ||
            settings.Temperature is < 0 or > 1 || settings.MaxTokens <= 0 ||
            settings.MaxFilesPerBundle <= 0 || settings.MaxDiffLines <= 0 ||
            settings.MaxScopeBlocks <= 0 || settings.MaxScopeLines <= 0 ||
            settings.AdaptiveContextLines < 0 || settings.MaxReferencedSymbols < 0 ||
            settings.DomainNotes?.Any(note =>
                note.Key is not ("dee" or "orchestration" or "deployment") || string.IsNullOrWhiteSpace(note.Value)) == true)
        {
            throw new InvalidOperationException("The central AI policy settings are invalid or incompatible with this analyzer.");
        }

        return new OfficialAiPolicy(settings, package.Prompt, package.PackageVersion);
    }

    public static string ReadCredential(string? tokenFile, string? interactiveCredential = null)
    {
        var token = string.IsNullOrWhiteSpace(tokenFile)
            ? (interactiveCredential ?? Environment.GetEnvironmentVariable(CredentialVariable))?.Trim()
            : File.ReadAllText(tokenFile).Trim();
        if (string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException($"Set {CredentialVariable}, use --bedrock-token-file, or start the interactive menu to enter a Bedrock key.");
        }
        if (!Regex.IsMatch(token, @"\A[A-Za-z0-9+/_=-]+\z", RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("The Bedrock credential must be a single API key.");
        }
        return token;
    }

    public TemporaryConfig CreateConfig()
    {
        var directory = Directory.CreateTempSubdirectory("cmf-pr-policy-");
        var promptPath = Path.Combine(directory.FullName, "review_prompt.md");
        var config = new TemporaryConfig(Path.Combine(directory.FullName, "config.json"), promptPath, directory.FullName);
        var payload = new
        {
            llm = new
            {
                provider = settings.Provider,
                model = settings.Model,
                // code-review-ai-cli 2.5.0 omits the Converse parameter when its setting is 99.
                temperature = settings.Temperature ?? 99,
                max_tokens = settings.MaxTokens
            },
            bedrock = new { region = settings.Region },
            review = new
            {
                custom_prompt_file = promptPath,
                verbosity = settings.Verbosity,
                max_files_per_bundle = settings.MaxFilesPerBundle,
                max_diff_lines = settings.MaxDiffLines,
                max_scope_blocks = settings.MaxScopeBlocks,
                max_scope_lines = settings.MaxScopeLines,
                adaptive_context_lines = settings.AdaptiveContextLines,
                max_referenced_symbols = settings.MaxReferencedSymbols,
                excluded_paths = new[] { ".cmf-pr-analyzer/" }
            },
            pr = new { auto_post_comments = false, dry_run = true },
            output = new { format = "json", color_output = false },
            debug = new { dump = false }
        };

        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var promptStream = new FileStream(promptPath, options))
            {
                promptStream.Write(prompt);
            }
            using var stream = new FileStream(config.Path, options);
            JsonSerializer.Serialize(stream, payload);
            return config;
        }
        catch
        {
            config.Dispose();
            throw;
        }
    }

    private sealed record Settings(string Version, string Provider, string Model, string Region, double? Temperature,
        int MaxTokens, string Verbosity, int MaxFilesPerBundle, int MaxDiffLines,
        int MaxScopeBlocks, int MaxScopeLines, int AdaptiveContextLines, int MaxReferencedSymbols,
        string[]? ExcludedPaths, Dictionary<string, string>? DomainNotes, bool ActionableFindingsOnly);

    private sealed record PolicyPackage(string PackageVersion, Settings Settings, byte[] Prompt);

    public sealed class TemporaryConfig : IDisposable
    {
        private readonly string directory;
        private readonly string promptPath;

        internal TemporaryConfig(string path, string promptPath, string directory)
        {
            Path = path;
            this.promptPath = promptPath;
            this.directory = directory;
        }

        public string Path { get; }
        internal string RoslynContextPath => System.IO.Path.Combine(directory, "roslyn-context.json");

        public void Dispose()
        {
            File.Delete(Path);
            File.Delete(promptPath);
            File.Delete(RoslynContextPath);
            Directory.Delete(directory);
        }
    }
}
