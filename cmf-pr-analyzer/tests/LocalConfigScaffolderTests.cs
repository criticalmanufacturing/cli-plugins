using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class LocalConfigScaffolderTests
{
    [Fact]
    public async Task Init_CreatesOnlyLocalConfigAndPreservesExistingPipeline()
    {
        var repository = Directory.CreateTempSubdirectory("cmf-pr-init-");
        try
        {
            var runner = new ProcessRunner();
            var timeout = TimeSpan.FromSeconds(30);
            var git = await runner.RunAsync("git", ["init", "--quiet"], repository.FullName, timeout);
            Assert.Equal(0, git.ExitCode);
            var builds = repository.CreateSubdirectory("Builds");
            var pipeline = Path.Combine(builds.FullName, "PR-Changes.yml");
            const string original = "steps:\n- checkout: self\n";
            File.WriteAllText(pipeline, original);

            var app = typeof(TerminalMenu).Assembly.Location;
            var result = await runner.RunAsync("dotnet",
                [app, "init", "--provider", "ollama", "--model", "test-model"],
                repository.FullName, timeout);

            Assert.True(result.ExitCode == 0, result.StandardError);
            Assert.Equal(original, File.ReadAllText(pipeline));
            Assert.Equal(pipeline, Assert.Single(Directory.GetFiles(builds.FullName, "*", SearchOption.AllDirectories)));
            var configuration = Path.Combine(repository.FullName, ".cmf-pr-analyzer", "ai-review.config.yaml");
            Assert.Contains("pat: \"\"", File.ReadAllText(configuration));
            Assert.Contains("/.cmf-pr-analyzer/", File.ReadAllText(Path.Combine(repository.FullName, ".git", "info", "exclude")));
        }
        finally
        {
            repository.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Create_WritesSerenoCompatibleConfigWithoutInteractivePrompts()
    {
        var root = Path.Combine(Path.GetTempPath(), "cmf-pr-analyzer-tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, ".cmf-pr-analyzer", "config.yaml");

        try
        {
            var createdPath = await new LocalConfigScaffolder().CreateAsync(new ScaffoldOptions(
                root,
                configPath,
                "bedrock",
                "model-id",
                "",
                "https://bedrock.example",
                "http://localhost:11434",
                "eu-west-1",
                "access",
                "secret",
                "session",
                "profile",
                "https://tfs.example",
                "DefaultCollection",
                "Project",
                "Repository",
                "pat",
                "review_prompt.md",
                false));

            var yaml = File.ReadAllText(createdPath);
            Assert.Contains("provider: \"bedrock\"", yaml);
            Assert.Contains("session_token: \"session\"", yaml);
            Assert.Contains("custom_prompt_file: \"review_prompt.md\"", yaml);
            Assert.Contains("pat: \"pat\"", yaml);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
