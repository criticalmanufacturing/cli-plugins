using System.Globalization;
using System.Text.RegularExpressions;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

internal sealed class PullRequestLineMap(string repositoryRoot, PullRequestRevision revision, TimeSpan timeout)
{
    private static readonly Regex HunkHeader = new(@"(?m)^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant);
    private readonly Dictionary<(string Path, string Base, bool IgnoreWhitespace), DiffHunk[]> cache = new();
    private readonly Dictionary<string, bool> matchesSource = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> deletedFiles = new(StringComparer.Ordinal);
    private readonly ProcessRunner git = new();

    public async Task<bool> ContainsAsync(string path, int line, CancellationToken cancellationToken)
    {
        return revision.Common is { } common &&
            (await ReadDiffAsync(path, common, ignoreWhitespace: false, cancellationToken)).Any(hunk => hunk.ContainsNew(line));
    }

    public async Task<bool> IsLineEditedSinceAsync(string path, int line, string previousSource, int? previousLine,
        CancellationToken cancellationToken)
    {
        var hunks = await ReadDiffAsync(path, previousSource, ignoreWhitespace: true, cancellationToken);
        return hunks.Any(hunk => hunk.OldCount > 0 && (previousLine is int observedLine
            ? hunk.ContainsOld(observedLine) && hunk.ContainsEdit(line)
            // Earlier thread metadata only recorded the commit. Require an actual replacement
            // at the tracked line when the original line number is unavailable.
            : hunk.ContainsNew(line)));
    }

    public async Task<bool> IsFileDeletedSinceAsync(string path, string previousSource, CancellationToken cancellationToken)
    {
        if (!deletedFiles.TryGetValue(previousSource, out var deleted))
        {
            // Compare whole trees so that a rename can be paired with its destination.
            var result = await git.RunAsync("git", ["--no-replace-objects", "diff", "--no-ext-diff", "--no-textconv",
                "--find-renames", "--diff-filter=D", "--name-only", "-z", previousSource, revision.Source, "--"],
                repositoryRoot, timeout, cancellationToken: cancellationToken);
            deleted = result.ExitCode == 0 && string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            deletedFiles.Add(previousSource, deleted);
        }

        return deleted.Contains(path);
    }

    private async Task<DiffHunk[]> ReadDiffAsync(string path, string baseCommit, bool ignoreWhitespace,
        CancellationToken cancellationToken)
    {
        var key = (path, baseCommit, ignoreWhitespace);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        if (path.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            return [];
        }

        var pathspec = ":(top,literal)" + path;
        if (!matchesSource.TryGetValue(path, out var agreesWithSource))
        {
            // A PR build can scan the merge commit. Only anchor where its file still
            // agrees with the source side that Azure DevOps shows in the PR diff.
            var sourceMatchesCheckout = await git.RunAsync("git",
                ["diff", "--no-ext-diff", "--quiet", revision.Source, "--", pathspec],
                repositoryRoot, timeout, cancellationToken: cancellationToken);
            agreesWithSource = sourceMatchesCheckout.ExitCode == 0;
            matchesSource.Add(path, agreesWithSource);
        }
        if (!agreesWithSource)
        {
            return [];
        }

        var arguments = new List<string> { "diff", "--no-ext-diff", "--no-color", "--no-textconv", "--no-renames", "--unified=0" };
        if (ignoreWhitespace)
        {
            arguments.Add("--ignore-space-change");
        }
        arguments.AddRange([baseCommit, revision.Source, "--", pathspec]);
        var diff = await git.RunAsync("git", arguments, repositoryRoot, timeout, cancellationToken: cancellationToken);
        DiffHunk[] hunks = diff.ExitCode == 0
            ? HunkHeader.Matches(diff.StandardOutput).Select(match => new DiffHunk(
                ReadNumber(match.Groups[1]), ReadNumber(match.Groups[2]),
                ReadNumber(match.Groups[3]), ReadNumber(match.Groups[4]))).ToArray()
            : [];
        cache.Add(key, hunks);
        return hunks;
    }

    private static int ReadNumber(Group group) =>
        group.Success ? int.Parse(group.Value, CultureInfo.InvariantCulture) : 1;

    private readonly record struct DiffHunk(int OldStart, int OldCount, int NewStart, int NewCount)
    {
        public bool ContainsOld(int line) => Contains(OldStart, OldCount, line);
        public bool ContainsNew(int line) => Contains(NewStart, NewCount, line);

        // Git anchors a deletion after NewStart. Azure can track the comment to
        // either adjacent surviving line once the original line is gone.
        public bool ContainsEdit(int line) =>
            NewCount == 0 ? Contains(NewStart, 2, line) : ContainsNew(line);

        private static bool Contains(int start, int count, int line) =>
            line >= start && (long)line < (long)start + count;
    }
}
