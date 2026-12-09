namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public static class ChangedFilesResolver
{
    public static async Task<bool> MatchesPullRequestSourceAsync(
        string repositoryRoot, PullRequestRevision revision, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return (await ReadPullRequestSourceDifferencesAsync(repositoryRoot, revision, timeout, cancellationToken))?.Count == 0;
    }

    internal static async Task<IReadOnlySet<string>?> ReadPullRequestSourceDifferencesAsync(
        string repositoryRoot, PullRequestRevision revision, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await new ProcessRunner().RunAsync("git",
            ["diff", "--relative", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-textconv",
                revision.Source, "--", "."],
            repositoryRoot, timeout, cancellationToken: cancellationToken);
        return result.ExitCode == 0
            ? result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
    }

    public static async Task<ChangedFilesList> ResolvePullRequestAsync(
        string repositoryRoot, PullRequestRevision revision, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (revision.Common is null)
        {
            throw new ArgumentException("A pull request diff requires a common commit.", nameof(revision));
        }

        var diff = await new ProcessRunner().RunAsync("git",
            ["diff", "--relative", "--name-only", "-z", "--no-renames", "--diff-filter=d", revision.Common, revision.Source, "--", "."],
            repositoryRoot, timeout, cancellationToken: cancellationToken);
        var files = new HashSet<string>(StringComparer.Ordinal);
        AddFiles(files, diff, "Could not compare the pull request source with its common commit. Fetch both commits before running Roslyn.");
        return await WriteListAsync(files, cancellationToken);
    }

    public static async Task<ChangedFilesList> ResolveAsync(
        string repositoryRoot,
        string? explicitList,
        string? diffBase,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(explicitList))
        {
            var path = Path.GetFullPath(explicitList, repositoryRoot);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Changed-files list was not found: {path}", path);
            }

            return new ChangedFilesList(path, deleteOnDispose: false);
        }

        var git = new ProcessRunner();
        Task<ProcessResult> RunGitAsync(params string[] args) =>
            git.RunAsync("git", args, repositoryRoot, timeout, cancellationToken: cancellationToken);

        var gitRoot = await RunGitAsync("rev-parse", "--show-toplevel");
        if (gitRoot.ExitCode != 0)
        {
            throw new InvalidOperationException("Roslyn diff mode requires a Git repository. Use --all-files to scan without Git.");
        }

        var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        AddFiles(files, await RunGitAsync("diff", "--relative", "--name-only", "-z", "--no-renames", "--diff-filter=d", "HEAD", "--", "."), "Could not read the working-tree diff against HEAD.");
        AddFiles(files, await RunGitAsync("ls-files", "-z", "--others", "--exclude-standard", "--", ".", ":(exclude).cmf-pr-analyzer"), "Could not list untracked files.");

        var baseRef = FirstNonBlank(diffBase, Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_DIFF_BASE"));
        if (baseRef is null)
        {
            var target = Environment.GetEnvironmentVariable("SYSTEM_PULLREQUEST_TARGETBRANCH")?.Trim();
            baseRef = target?.StartsWith("refs/heads/", StringComparison.Ordinal) == true
                ? $"refs/remotes/origin/{target["refs/heads/".Length..]}"
                : FirstNonBlank(target, null);
        }

        if (baseRef is not null)
        {
            var revision = await RunGitAsync("rev-parse", "--verify", "--end-of-options", $"{baseRef}^{{commit}}");
            if (revision.ExitCode != 0)
            {
                throw new InvalidOperationException($"Could not resolve Git diff base '{baseRef}'. Fetch the target ref or supply a valid --diff-base.");
            }

            var baseDiff = await RunGitAsync("diff", "--relative", "--name-only", "-z", "--no-renames", "--diff-filter=d", $"{revision.StandardOutput.Trim()}...HEAD", "--", ".");
            AddFiles(files, baseDiff, $"Could not compare Git diff base '{baseRef}' with HEAD. Check that the checkout includes their common history.");
        }

        return await WriteListAsync(files, cancellationToken);
    }

    private static async Task<ChangedFilesList> WriteListAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var list = new ChangedFilesList(Path.GetTempFileName(), deleteOnDispose: true);
        try
        {
            await File.WriteAllLinesAsync(list.Path, files.Order(StringComparer.Ordinal), cancellationToken);
            return list;
        }
        catch
        {
            list.Dispose();
            throw;
        }
    }

    private static void AddFiles(HashSet<string> files, ProcessResult result, string failureMessage)
    {
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{failureMessage} {result.StandardError.Trim()}".TrimEnd());
        }

        foreach (var file in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (file.Contains('\r') || file.Contains('\n'))
            {
                throw new InvalidOperationException("The changed-files list cannot represent Git paths containing line breaks.");
            }

            files.Add(file);
        }
    }

    private static string? FirstNonBlank(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim() :
        !string.IsNullOrWhiteSpace(second) ? second.Trim() : null;
}

public sealed class ChangedFilesList : IDisposable
{
    private readonly bool deleteOnDispose;

    internal ChangedFilesList(string path, bool deleteOnDispose)
    {
        Path = path;
        this.deleteOnDispose = deleteOnDispose;
    }

    public string Path { get; }

    public void Dispose()
    {
        if (deleteOnDispose)
        {
            File.Delete(Path);
        }
    }
}
