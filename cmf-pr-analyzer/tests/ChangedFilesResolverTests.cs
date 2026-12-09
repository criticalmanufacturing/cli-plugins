using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class ChangedFilesResolverTests : IDisposable
{
    private readonly DirectoryInfo repository = Directory.CreateTempSubdirectory("cmf-pr-diff-");
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(30);
    private readonly ProcessRunner git = new();

    [Fact]
    public async Task ResolveAsync_CombinesBranchWorkingTreeAndUntrackedFiles()
    {
        await GitAsync("init");
        File.WriteAllText(Path.Combine(repository.FullName, ".gitignore"), "Ignored.cs\n");
        File.WriteAllText(Path.Combine(repository.FullName, "Modified.cs"), "");
        File.WriteAllText(Path.Combine(repository.FullName, "Deleted.cs"), "");
        await GitAsync("add", ".");
        await CommitAsync("Base");
        await GitAsync("branch", "review-base");
        File.WriteAllText(Path.Combine(repository.FullName, "Branch change.cs"), "");
        await GitAsync("add", ".");
        await CommitAsync("Branch");
        File.AppendAllText(Path.Combine(repository.FullName, "Modified.cs"), "// edited");
        File.Delete(Path.Combine(repository.FullName, "Deleted.cs"));
        File.WriteAllText(Path.Combine(repository.FullName, "New ação.cs"), "");
        File.WriteAllText(Path.Combine(repository.FullName, "Ignored.cs"), "");
        Directory.CreateDirectory(Path.Combine(repository.FullName, ".cmf-pr-analyzer"));
        File.WriteAllText(Path.Combine(repository.FullName, ".cmf-pr-analyzer", "results.sarif"), "");

        string temporaryPath;
        using (var files = await ChangedFilesResolver.ResolveAsync(repository.FullName, null, "refs/heads/review-base", timeout))
        {
            temporaryPath = files.Path;
            Assert.Equal(
                new[] { "Branch change.cs", "Modified.cs", "New ação.cs" },
                File.ReadAllLines(files.Path));
        }

        Assert.False(File.Exists(temporaryPath));
    }

    [Fact]
    public async Task ResolvePullRequestAsync_UsesPinnedCommitsWithoutIncludingCheckoutChanges()
    {
        await GitAsync("init");
        await CommitAsync("Base");
        var common = await HeadAsync();
        File.WriteAllText(Path.Combine(repository.FullName, "FromPr.cs"), "// PR file");
        await GitAsync("add", ".");
        await CommitAsync("PR source");
        var source = await HeadAsync();
        File.AppendAllText(Path.Combine(repository.FullName, "FromPr.cs"), "\n// merge changed the reviewed file");
        File.WriteAllText(Path.Combine(repository.FullName, "TargetOnly.cs"), "// target change on merge checkout");
        await GitAsync("add", ".");
        await CommitAsync("Additional merge content");
        var merge = await HeadAsync();
        File.WriteAllText(Path.Combine(repository.FullName, "Untracked.cs"), "// local file");

        var revision = new PullRequestRevision(source, common, merge, common, 2);
        using var files = await ChangedFilesResolver.ResolvePullRequestAsync(repository.FullName, revision, timeout);

        Assert.Equal(new[] { "FromPr.cs" }, File.ReadAllLines(files.Path));
        Assert.False(await ChangedFilesResolver.MatchesPullRequestSourceAsync(repository.FullName, revision, timeout));
        await GitAsync("checkout", "--detach", source);
        Assert.True(await ChangedFilesResolver.MatchesPullRequestSourceAsync(repository.FullName, revision, timeout));
    }

    [Fact]
    public async Task ResolveAsync_ThrowsWhenRequestedBaseIsMissing()
    {
        await GitAsync("init");
        await CommitAsync("Base");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ChangedFilesResolver.ResolveAsync(repository.FullName, null, "missing-review-base", timeout));

        Assert.Contains("Could not resolve Git diff base 'missing-review-base'", exception.Message);
    }

    [Fact]
    public async Task ResolveAsync_DoesNotRemoveCallerOwnedList()
    {
        var callerPath = Path.Combine(repository.FullName, "files.txt");
        File.WriteAllText(callerPath, "File.cs");
        using (var files = await ChangedFilesResolver.ResolveAsync(repository.FullName, "files.txt", null, timeout))
        {
            Assert.Equal(callerPath, files.Path);
        }

        Assert.True(File.Exists(callerPath));
    }

    private Task CommitAsync(string message) =>
        GitAsync("-c", "user.name=PR Analyzer Test", "-c", "user.email=analyzer@example.invalid",
            "-c", "commit.gpgSign=false", "commit", "--allow-empty", "-m", message);

    private async Task<string> HeadAsync()
    {
        var result = await git.RunAsync("git", ["rev-parse", "HEAD"], repository.FullName, timeout);
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private async Task GitAsync(params string[] args)
    {
        var result = await git.RunAsync("git", args, repository.FullName, timeout);
        Assert.True(result.ExitCode == 0, result.StandardError);
    }

    public void Dispose()
    {
        foreach (var file in repository.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.IsReadOnly = false;
        }

        repository.Delete(recursive: true);
    }
}
