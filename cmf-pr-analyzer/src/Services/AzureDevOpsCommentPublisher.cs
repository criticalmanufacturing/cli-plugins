using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public sealed record PullRequestTarget(
    string CollectionUrl, string Project, string Repository, string Id, string Token, string TokenScheme)
{
    internal string RepositoryEndpoint =>
        $"{CollectionUrl.TrimEnd('/')}/{Uri.EscapeDataString(Project)}/_apis/git/repositories/" +
        Uri.EscapeDataString(Repository);
    internal string Endpoint => $"{RepositoryEndpoint}/pullRequests/{Uri.EscapeDataString(Id)}";

    public override string ToString() => Endpoint;
}

public sealed record PullRequestRevision(string Source, string Target, string? Merge, string? Common, int? Iteration);

public sealed class AzureDevOpsCommentPublisher(HttpClient httpClient)
{
    private const string ApiVersion = "api-version=7.1";
    private const string SummaryMarker = "<!-- cmf-pr-analyzer -->";
    private const string FindingPrefix = "<!-- cmf-pr-analyzer-finding:";
    private const string MarkerSuffix = " -->";
    private static readonly JsonSerializerOptions MetadataOptions = new(JsonSerializerDefaults.Web);

    public async Task<PullRequestRevision> GetRevisionAsync(
        PullRequestTarget target, CancellationToken cancellationToken, bool requireActive = true)
    {
        using var request = await ReadAsync(target, target.Endpoint, cancellationToken);
        var pullRequest = request.RootElement;
        if (requireActive && GetString(pullRequest, "status") != "active")
        {
            throw new InvalidOperationException("The Azure DevOps pull request is no longer active.");
        }

        if (!IsTrue(pullRequest, "supportsIterations"))
        {
            return new PullRequestRevision(GetCommit(pullRequest, "lastMergeSourceCommit"),
                GetCommit(pullRequest, "lastMergeTargetCommit"), TryGetCommit(pullRequest, "lastMergeCommit"), null, null);
        }

        using var iterations = await ReadAsync(target, target.Endpoint + "/iterations", cancellationToken);
        var latest = iterations.RootElement.GetProperty("value").EnumerateArray()
            .OrderByDescending(iteration => iteration.GetProperty("id").GetInt32())
            .First();
        var iterationSource = GetCommit(latest, "sourceRefCommit");
        var iterationId = latest.GetProperty("id").GetInt32();
        var common = GetCommit(latest, "commonRefCommit");
        if (!requireActive)
        {
            return new PullRequestRevision(iterationSource, TryGetCommit(latest, "targetRefCommit") ?? common,
                TryGetCommit(pullRequest, "lastMergeSourceCommit") == iterationSource
                    ? TryGetCommit(pullRequest, "lastMergeCommit") : null, common, iterationId);
        }

        if (iterationSource != GetCommit(pullRequest, "lastMergeSourceCommit"))
        {
            throw new InvalidOperationException("Azure DevOps is still computing the merge for the latest pull request iteration.");
        }

        return new PullRequestRevision(iterationSource, GetCommit(pullRequest, "lastMergeTargetCommit"),
            GetCommit(pullRequest, "lastMergeCommit"), common, iterationId);
    }

    public async Task PublishAsync(
        PullRequestTarget target,
        PullRequestRevision revision,
        string repositoryRoot,
        TimeSpan gitTimeout,
        IReadOnlyCollection<Diagnostic> diagnostics,
        IReadOnlySet<string> completeAnalyzers,
        Func<IReadOnlyCollection<Diagnostic>, string> buildSummary,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? aiReviewedPaths = null)
    {
        var connectionUrl = target.CollectionUrl.TrimEnd('/') + "/_apis/connectionData?api-version=7.1-preview.1";
        using var connection = await ReadAsync(target, connectionUrl, cancellationToken);
        var owner = GetString(connection.RootElement.GetProperty("authorizedUser"), "id");
        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new InvalidOperationException("Could not identify the Azure DevOps comment author.");
        }

        var threadsUrl = target.Endpoint + "/threads";
        var listUrl = revision.Iteration is int iteration ? threadsUrl + $"?$iteration={iteration}&$baseIteration={iteration}" : threadsUrl;
        using var existing = await ReadAsync(target, listUrl, cancellationToken);
        var threads = ReadManagedThreads(existing.RootElement, owner).OrderBy(thread => thread.Id).ToArray();
        var inlineThreads = threads.Where(thread => thread.Identity is not null).ToArray();
        var locatedFindings = diagnostics
            .Where(diagnostic => diagnostic.Path is not null && diagnostic.StartLine is > 0)
            .ToArray();

        var changes = revision.Iteration is int id && (locatedFindings.Length > 0 || inlineThreads.Any(thread => thread.IsOpen))
            ? await ReadChangesAsync(target, id, cancellationToken)
            : new Dictionary<string, int>(StringComparer.Ordinal);
        var lineMap = new PullRequestLineMap(repositoryRoot, revision, gitTimeout);
        async Task<int?> FindChangeIdAsync(string? path, int? line) =>
            path is not null && line is > 0 && changes.TryGetValue(path, out var changeId) &&
            await lineMap.ContainsAsync(path, line.Value, cancellationToken)
                ? changeId : null;

        async Task<bool> IsThreadInScopeAsync(ManagedThread thread) =>
            thread.Identity is null || await FindChangeIdAsync(thread.Path, thread.Line) is not null;

        var anchors = new Dictionary<Diagnostic, int>();
        var findings = new List<(Diagnostic Diagnostic, ThreadIdentity Identity)>();
        foreach (var finding in locatedFindings)
        {
            var diagnostic = finding;
            var changeId = await FindChangeIdAsync(diagnostic.Path, diagnostic.StartLine);
            if (changeId is null && diagnostic.QueryCreation is { } creation &&
                diagnostic.Origins.FirstOrDefault(origin => origin.Tool == "ai-code-review" &&
                    origin.StartLine == creation.Line) is { } origin &&
                await FindChangeIdAsync(diagnostic.Path, creation.Line) is int creationChangeId)
            {
                // The verified creation site can anchor the discussion when the
                // execution is outside the PR diff. Keep the report's primary location.
                diagnostic = diagnostic with { StartLine = creation.Line, StartColumn = origin.StartColumn };
                changeId = creationChangeId;
            }
            if (changeId is int anchor)
            {
                anchors.Add(diagnostic, anchor);
            }
            findings.Add((diagnostic, CreateIdentity(diagnostic, revision.Source)));
        }

        var summary = SummaryMarker + "\n" + buildSummary(anchors.Keys);
        await EnsureCurrentRevisionAsync(target, revision, cancellationToken);
        var created = false;
        var summaryThread = threads.Where(thread => thread.Identity is null)
            .OrderByDescending(thread => thread.IsOpen).FirstOrDefault();
        if (summaryThread is null)
        {
            await CreateThreadAsync(target, threadsUrl, summary, null, null, cancellationToken);
            created = true;
        }
        else
        {
            await UpdateContentAsync(target, threadsUrl, summaryThread, summary, cancellationToken);
            if (summaryThread.IsOpen && !summaryThread.HasReplies)
            {
                await SetThreadStatusAsync(target, threadsUrl, summaryThread.Id, "closed", cancellationToken);
            }
        }

        var retained = new HashSet<int>();
        var duplicateThreads = new HashSet<int>(threads.Where(thread =>
            thread.Identity is null && thread.Id != summaryThread?.Id && thread.IsOpen && !thread.HasReplies).Select(thread => thread.Id));
        foreach (var (diagnostic, identity) in findings.OrderByDescending(finding => anchors.ContainsKey(finding.Diagnostic)))
        {
            var exact = inlineThreads.Where(thread => thread.Identity!.Exact.Intersect(identity.Exact).Any()).ToArray();
            var candidates = exact.Length > 0 ? exact : inlineThreads
                .Where(thread => thread.Identity!.Stable.Intersect(identity.Stable).Any()).ToArray();

            // Multiple findings with the same stable identity cannot be distinguished after a move.
            // Keep the existing discussions and report the current findings in the summary.
            var ambiguous = exact.Length == 0 && candidates.Length > 0 &&
                (candidates.Length != 1 || findings.Count(finding =>
                    finding.Identity.Stable.Intersect(candidates[0].Identity!.Stable).Any()) != 1);
            if (ambiguous)
            {
                retained.UnionWith(candidates.Select(thread => thread.Id));
                continue;
            }

            if (candidates.Length == 0)
            {
                var possibleRewordings = inlineThreads.Where(thread => thread.IsOpen &&
                    thread.Path == diagnostic.Path && thread.Line == diagnostic.StartLine &&
                    (diagnostic.StartColumn is null || thread.Column is null || thread.Column == diagnostic.StartColumn) &&
                    thread.Identity!.Rules is { } rules && rules.Intersect(identity.Rules!).Any() &&
                    !findings.Any(finding => finding.Identity.Exact.Intersect(thread.Identity.Exact).Any())).ToArray();
                if (possibleRewordings.Length > 0)
                {
                    // Same location and rule are insufficient to merge different problems.
                    // Preserve the open discussion and show the new evidence in the summary.
                    retained.UnionWith(possibleRewordings.Select(thread => thread.Id));
                    continue;
                }
            }

            if (!anchors.TryGetValue(diagnostic, out var changeId))
            {
                // A finding outside the current diff can still prove that an existing issue persists.
                // It cannot authorize editing, reopening or creating an inline discussion.
                retained.UnionWith(candidates.Select(thread => thread.Id));
                continue;
            }

            var match = candidates.OrderByDescending(thread => thread.IsOpen)
                .FirstOrDefault(thread => !retained.Contains(thread.Id));
            if (match is not null)
            {
                retained.Add(match.Id);
                if (!await IsThreadInScopeAsync(match))
                {
                    continue;
                }

                // Exact identities or independent evidence of the same occurrence can prove a duplicate.
                duplicateThreads.UnionWith(exact.Where(thread => thread.Id != match.Id).Select(thread => thread.Id));
                var previousAiDuplicates = inlineThreads.Where(thread => thread.Id != match.Id && thread.IsOpen &&
                    !thread.HasReplies && IsPreviousEquivalentDuplicate(thread, diagnostic));
                duplicateThreads.UnionWith(previousAiDuplicates.Select(thread => thread.Id));
                var updated = identity with
                {
                    Tools = Combine(identity.Tools, match.Identity!.Tools),
                    Exact = Combine(identity.Exact, match.Identity.Exact.Take(16).ToArray()),
                    Stable = Combine(identity.Stable, match.Identity.Stable.Take(16).ToArray()),
                    Rules = Combine(identity.Rules!, match.Identity.Rules ?? [])
                };
                if (match.IsOpen || match.Status == "fixed")
                {
                    await UpdateContentAsync(target, threadsUrl, match, BuildInlineContent(diagnostic, updated), cancellationToken);
                }

                if (match.Status == "fixed")
                {
                    await SetThreadStatusAsync(target, threadsUrl, match.Id, "active", cancellationToken);
                }
            }
            else if (candidates.Length == 0)
            {
                // Azure Repos can reject a zero-offset span even for a valid changed line.
                var column = Math.Max(1, diagnostic.StartColumn.GetValueOrDefault(1) - 1);
                var position = new { line = diagnostic.StartLine!.Value, offset = column };
                await CreateThreadAsync(target, threadsUrl, BuildInlineContent(diagnostic, identity),
                    new { filePath = "/" + diagnostic.Path, rightFileStart = position, rightFileEnd = position },
                    new { changeTrackingId = changeId, iterationContext = new { firstComparingIteration = revision.Iteration, secondComparingIteration = revision.Iteration } },
                    cancellationToken);
                created = true;
            }
        }

        var redundant = threads.Where(thread => duplicateThreads.Contains(thread.Id) && !retained.Contains(thread.Id) && thread.IsOpen);
        var corrected = inlineThreads.Where(thread => !retained.Contains(thread.Id) && thread.IsOpen &&
            !duplicateThreads.Contains(thread.Id));
        var resolutions = new List<(int Id, string Status)>();
        foreach (var (thread, status) in redundant.Select(thread => (thread, "closed"))
            .Concat(corrected.Select(thread => (thread, "fixed"))))
        {
            var inScope = await IsThreadInScopeAsync(thread);
            if (status == "closed" ? inScope : await CanResolveAbsentFindingAsync(thread, revision.Source, inScope,
                completeAnalyzers, aiReviewedPaths, lineMap, cancellationToken))
            {
                resolutions.Add((thread.Id, status));
            }
        }
        if (resolutions.Count > 0)
        {
            await EnsureCurrentRevisionAsync(target, revision, cancellationToken);
            foreach (var resolution in resolutions)
            {
                await SetThreadStatusAsync(target, threadsUrl, resolution.Id, resolution.Status, cancellationToken);
            }
        }

        if (created)
        {
            // Azure DevOps does not offer a conditional create for threads. Reconcile
            // identical markers again so overlapping runs can converge on one open thread.
            using var latest = await ReadAsync(target, listUrl, cancellationToken);
            var duplicates = new List<ManagedThread>();
            foreach (var group in ReadManagedThreads(latest.RootElement, owner).Where(thread => thread.IsOpen)
                .GroupBy(thread => FirstLine(thread.Content), StringComparer.Ordinal).Where(group => group.Skip(1).Any()))
            {
                var canonicalFound = false;
                foreach (var thread in group.OrderBy(thread => thread.Id))
                {
                    if (await IsThreadInScopeAsync(thread))
                    {
                        if (canonicalFound)
                        {
                            duplicates.Add(thread);
                        }
                        canonicalFound = true;
                    }
                }
            }
            if (duplicates.Count > 0)
            {
                await EnsureCurrentRevisionAsync(target, revision, cancellationToken);
                foreach (var duplicate in duplicates)
                {
                    await SetThreadStatusAsync(target, threadsUrl, duplicate.Id, "closed", cancellationToken);
                }
            }
        }
    }

    private async Task EnsureCurrentRevisionAsync(
        PullRequestTarget target, PullRequestRevision expected, CancellationToken cancellationToken)
    {
        if (await GetRevisionAsync(target, cancellationToken) != expected)
        {
            throw new InvalidOperationException("The pull request revision changed during analysis. Review the current revision before publishing.");
        }
    }

    private async Task<Dictionary<string, int>> ReadChangesAsync(PullRequestTarget target, int iteration, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, int>(StringComparer.Ordinal);
        var skip = 0;
        var top = 100;
        while (true)
        {
            var uri = target.Endpoint + $"/iterations/{iteration}/changes?$compareTo=0&$top={top}&$skip={skip}";
            using var page = await ReadAsync(target, uri, cancellationToken);
            if (!page.RootElement.TryGetProperty("changeEntries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("Azure DevOps returned an invalid iteration changes page.");
            }

            foreach (var change in entries.EnumerateArray())
            {
                if (change.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object &&
                    !IsTrue(item, "isFolder") &&
                    GetString(item, "path") is { } path && GetInt(change, "changeTrackingId") is > 0 and var changeId)
                {
                    if (!files.TryAdd(path.TrimStart('/'), changeId))
                    {
                        throw new InvalidOperationException("Azure DevOps returned a repeated path in the iteration changes.");
                    }
                }
            }

            var nextSkip = ReadContinuationValue(page.RootElement, "nextSkip");
            var nextTop = ReadContinuationValue(page.RootElement, "nextTop");
            if (nextSkip == 0 && nextTop == 0)
            {
                return files;
            }

            if (nextSkip <= skip || nextTop is < 1 or > 2000 || entries.GetArrayLength() == 0)
            {
                throw new InvalidOperationException("Azure DevOps returned an invalid iteration changes continuation.");
            }

            skip = nextSkip;
            top = nextTop;
        }
    }

    private static int ReadContinuationValue(JsonElement page, string property)
    {
        if (!page.TryGetProperty(property, out var value))
        {
            return 0;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw new InvalidOperationException("Azure DevOps returned an invalid iteration changes continuation.");
    }

    private static string[] Combine(string[] current, string[] previous) =>
        current.Union(previous, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static async Task<bool> CanResolveAbsentFindingAsync(ManagedThread thread, string sourceCommit, bool inScope,
        IReadOnlySet<string> completeAnalyzers, IReadOnlySet<string>? aiReviewedPaths,
        PullRequestLineMap lineMap, CancellationToken cancellationToken)
    {
        var identity = thread.Identity!;
        if (identity.Tools.Length == 0 || !identity.Tools.All(completeAnalyzers.Contains))
        {
            return false;
        }

        var sourceChanged = IsCommitHash(identity.ObservedSourceCommit) &&
            !string.Equals(identity.ObservedSourceCommit, sourceCommit, StringComparison.OrdinalIgnoreCase);
        if (!inScope)
        {
            return !thread.HasReplies && sourceChanged && identity.ObservedPath is { } deletedPath &&
                (thread.Path is null || thread.Path == deletedPath) &&
                await lineMap.IsFileDeletedSinceAsync(deletedPath, identity.ObservedSourceCommit!, cancellationToken);
        }

        if (!identity.Tools.Contains("ai-code-review", StringComparer.Ordinal))
        {
            return true;
        }

        // A missing model finding needs evidence of an edit at its observed location.
        return sourceChanged &&
            thread.Path is { } path && thread.Line is > 0 and var line &&
            (aiReviewedPaths is null || aiReviewedPaths.Contains(path)) &&
            (identity.ObservedPath is null || string.Equals(identity.ObservedPath, path, StringComparison.Ordinal)) &&
            await lineMap.IsLineEditedSinceAsync(path, line, identity.ObservedSourceCommit!, identity.ObservedLine, cancellationToken);
    }

    private static ThreadIdentity CreateIdentity(Diagnostic diagnostic, string sourceCommit)
    {
        var exact = diagnostic.Origins.Select(origin => origin.Fingerprint).Append(diagnostic.Fingerprint)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var stable = diagnostic.Origins.Select(origin =>
        {
            var subject = origin.CodeAnchor ?? origin.Message;
            var input = JsonSerializer.Serialize(new { origin.Tool, origin.RuleId, diagnostic.Path, subject });
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new ThreadIdentity(exact, stable,
            diagnostic.Origins.Select(origin => origin.Tool).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            diagnostic.Origins.Select(origin => $"{origin.Tool}/{origin.RuleId}").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            sourceCommit, diagnostic.Path, diagnostic.StartLine);
    }

    private static string BuildInlineContent(Diagnostic diagnostic, ThreadIdentity identity)
    {
        var metadata = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(identity, MetadataOptions));
        var suggestion = string.IsNullOrWhiteSpace(diagnostic.Suggestion)
            ? string.Empty
            : $"\n\n**Suggestion:** {diagnostic.Suggestion}";
        return $"{FindingPrefix}v2:{metadata}{MarkerSuffix}\n**{diagnostic.SourceLabel}**: {diagnostic.Message}{suggestion}";
    }

    private static bool IsPreviousEquivalentDuplicate(ManagedThread thread, Diagnostic diagnostic)
    {
        if (thread.Identity?.Rules is not [var aiRule] ||
            !aiRule.StartsWith("ai-code-review/", StringComparison.Ordinal) ||
            thread.Path != diagnostic.Path || thread.Line != diagnostic.StartLine ||
            !diagnostic.Origins.Any(origin => origin.Tool == "ai-code-review" && $"{origin.Tool}/{origin.RuleId}" == aiRule))
        {
            return false;
        }

        var prefix = $"**{aiRule}**: ";
        var message = thread.Content[(thread.Content.IndexOf('\n') + 1)..];
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        message = message[prefix.Length..];
        var parts = message.Split("\n\n**Suggestion:** ", 2, StringSplitOptions.None);
        var previous = new Diagnostic("ai-code-review", aiRule[("ai-code-review/".Length)..], parts[0],
            diagnostic.Level, thread.Path, thread.Line, thread.Column, parts.Length == 2 ? parts[1] : null, "");
        return FindingEquivalence.IsSameOccurrence(diagnostic, previous);
    }

    private static IEnumerable<ManagedThread> ReadManagedThreads(JsonElement root, string owner)
    {
        foreach (var thread in root.GetProperty("value").EnumerateArray())
        {
            if (IsTrue(thread, "isDeleted") || !thread.TryGetProperty("comments", out var comments))
            {
                continue;
            }

            foreach (var comment in comments.EnumerateArray())
            {
                if (GetInt(comment, "parentCommentId") != 0 || IsTrue(comment, "isDeleted") ||
                    !comment.TryGetProperty("author", out var author) ||
                    !string.Equals(GetString(author, "id"), owner, StringComparison.OrdinalIgnoreCase) ||
                    GetString(comment, "content") is not { } content)
                {
                    continue;
                }

                var firstLine = FirstLine(content);
                var status = GetString(thread, "status") ?? GetInt(thread, "status") switch
                {
                    1 => "active", 2 => "fixed", 4 => "closed", 6 => "pending", _ => ""
                };
                if (firstLine == SummaryMarker)
                {
                    var hasReplies = comments.EnumerateArray().Any(reply =>
                        GetInt(reply, "parentCommentId") != 0 && !IsTrue(reply, "isDeleted"));
                    yield return new ManagedThread(GetInt(thread, "id"), GetInt(comment, "id"), status, content, null,
                        HasReplies: hasReplies);
                }
                else if (ReadIdentity(firstLine) is { } identity)
                {
                    var location = thread.TryGetProperty("threadContext", out var context) && context.ValueKind == JsonValueKind.Object
                        ? context : default;
                    var position = location.ValueKind == JsonValueKind.Object &&
                        location.TryGetProperty("rightFileStart", out var start) && start.ValueKind == JsonValueKind.Object
                        ? start : default;
                    yield return new ManagedThread(GetInt(thread, "id"), GetInt(comment, "id"), status, content, identity,
                        location.ValueKind == JsonValueKind.Object ? GetString(location, "filePath")?.TrimStart('/') : null,
                        position.ValueKind == JsonValueKind.Object ? GetInt(position, "line") : null,
                        position.ValueKind == JsonValueKind.Object ? GetInt(position, "offset") + 1 : null);
                }
                break;
            }
        }
    }

    private static string FirstLine(string content) => content.Split('\n', 2)[0].TrimEnd('\r');

    private static ThreadIdentity? ReadIdentity(string marker)
    {
        if (!marker.StartsWith(FindingPrefix, StringComparison.Ordinal) || !marker.EndsWith(MarkerSuffix, StringComparison.Ordinal))
        {
            return null;
        }

        var key = marker[FindingPrefix.Length..^MarkerSuffix.Length];
        if (!key.StartsWith("v2:", StringComparison.Ordinal))
        {
            // Previous markers can be adopted by exact fingerprint; unknown provenance is never closed.
            return Regex.IsMatch(key, @"\A[0-9a-f]{64}\z") ? new ThreadIdentity([key], [], []) : null;
        }

        try
        {
            var identity = JsonSerializer.Deserialize<ThreadIdentity>(Convert.FromBase64String(key[3..]), MetadataOptions);
            return identity is { Exact.Length: > 0, Stable: not null, Tools: not null } ? identity : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    private Task UpdateContentAsync(PullRequestTarget target, string threadsUrl, ManagedThread thread, string content,
        CancellationToken cancellationToken) =>
        thread.Content.ReplaceLineEndings("\n") == content.ReplaceLineEndings("\n") ? Task.CompletedTask :
            WriteAsync(target, HttpMethod.Patch, $"{threadsUrl}/{thread.Id}/comments/{thread.CommentId}", new { content }, cancellationToken);

    private Task SetThreadStatusAsync(PullRequestTarget target, string threadsUrl, int id, string status,
        CancellationToken cancellationToken) =>
        WriteAsync(target, HttpMethod.Patch, $"{threadsUrl}/{id}", new { status }, cancellationToken);

    private Task CreateThreadAsync(PullRequestTarget target, string threadsUrl, string content, object? location, object? iteration,
        CancellationToken cancellationToken) =>
        WriteAsync(target, HttpMethod.Post, threadsUrl, new
        {
            comments = new[] { new { parentCommentId = 0, content, commentType = 1 } },
            status = location is null ? "closed" : "active",
            threadContext = location,
            pullRequestThreadContext = iteration
        }, cancellationToken);

    private async Task<JsonDocument> ReadAsync(PullRequestTarget target, string url, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(target, HttpMethod.Get, url);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private async Task WriteAsync(PullRequestTarget target, HttpMethod method, string url, object payload,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(target, method, url);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var reason = response.ReasonPhrase;
            try
            {
                using var details = JsonDocument.Parse(body);
                reason = GetString(details.RootElement, "message") ?? reason;
            }
            catch (JsonException)
            {
                // Only include structured service errors, which never contain the request credentials.
            }
            throw new HttpRequestException($"Azure DevOps {method} failed ({(int)response.StatusCode}): {reason}",
                null, response.StatusCode);
        }
    }

    internal static HttpRequestMessage CreateRequest(PullRequestTarget target, HttpMethod method, string url)
    {
        if (!url.Contains("api-version=", StringComparison.Ordinal))
        {
            url += (url.Contains('?') ? "&" : "?") + ApiVersion;
        }

        var credentials = target.TokenScheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes($":{target.Token}"))
            : target.Token;
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue(target.TokenScheme, credentials);
        return request;
    }

    private static string GetCommit(JsonElement element, string property) =>
        TryGetCommit(element, property) ??
        throw new InvalidOperationException($"Azure DevOps did not return a valid commit for '{property}'.");

    private static string? TryGetCommit(JsonElement element, string property)
    {
        var id = element.TryGetProperty(property, out var reference) && reference.ValueKind == JsonValueKind.Object
            ? GetString(reference, "commitId")
            : null;
        return IsCommitHash(id) ? id!.ToLowerInvariant() : null;
    }

    private static bool IsCommitHash(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-fA-F]{40}\z");

    private static bool IsTrue(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int GetInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) ? number : 0;

    private sealed record ThreadIdentity(string[] Exact, string[] Stable, string[] Tools, string[]? Rules = null,
        string? ObservedSourceCommit = null, string? ObservedPath = null, int? ObservedLine = null);

    private sealed record ManagedThread(int Id, int CommentId, string Status, string Content, ThreadIdentity? Identity,
        string? Path = null, int? Line = null, int? Column = null, bool HasReplies = false)
    {
        public bool IsOpen => Status is "active" or "pending";
    }
}
