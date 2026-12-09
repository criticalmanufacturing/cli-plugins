using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class AzureDevOpsCommentPublisherTests : IDisposable
{
    private static readonly PullRequestTarget Target =
        new("https://dev.azure.com/company", "Project", "Repository", "42", "test-token", "Basic");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly DirectoryInfo repository = Directory.CreateTempSubdirectory("cmf-pr-comment-");
    private readonly ProcessRunner git = new();
    private readonly FakeAzureDevOps azure = new();
    private string baseCommit = "";
    private string head = "";

    [Fact]
    public async Task ReadOnlyReviewUsesTheIterationWhenMergeMetadataIsStale()
    {
        azure.Base = new string('a', 40);
        azure.Head = new string('b', 40);
        azure.Iteration = 3;
        azure.MergeSource = new string('c', 40);
        azure.IterationTarget = new string('d', 40);
        azure.Status = "completed";
        using var http = new HttpClient(azure);
        var client = new AzureDevOpsCommentPublisher(http);

        var revision = await client.GetRevisionAsync(Target, CancellationToken.None, requireActive: false);

        Assert.Equal(new PullRequestRevision(azure.Head, azure.IterationTarget, null, azure.Base, 3), revision);
        Assert.Empty(azure.Writes);
    }

    [Fact]
    public async Task PublishesOneSummaryAndOneTrackedInlineCommentAcrossRetries()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        var finding = Finding(2, "first.Load()", "first", column: 3);
        var outsideDiff = Finding(1, "other.Save()", "outside");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);

        await PublishAsync(publisher, [finding, outsideDiff]);
        await PublishAsync(publisher, [finding, outsideDiff]);

        Assert.Equal(2, azure.Writes.Count);
        Assert.All(azure.Writes, write => Assert.Equal(HttpMethod.Post, write.Method));
        var summary = Assert.Single(azure.Writes, write => write.Body?["threadContext"] is null);
        Assert.Equal("closed", summary.Body!["status"]!.GetValue<string>());
        var inline = Assert.Single(azure.Writes, write => write.Body?["threadContext"] is not null);
        Assert.Equal("active", inline.Body!["status"]!.GetValue<string>());
        Assert.Equal("/Review.cs", inline.Body!["threadContext"]!["filePath"]!.GetValue<string>());
        Assert.Equal(2, inline.Body["threadContext"]!["rightFileStart"]!["offset"]!.GetValue<int>());
        Assert.Equal(9, inline.Body["pullRequestThreadContext"]!["changeTrackingId"]!.GetValue<int>());
        Assert.Equal(azure.Iteration, inline.Body["pullRequestThreadContext"]!["iterationContext"]!["firstComparingIteration"]!.GetValue<int>());
        Assert.Equal(new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":test-token"))),
            azure.LastAuthorization);
    }

    [Fact]
    public async Task PullRequestSummaryAndInlineCommentsOnlyIncludeChangedLines()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        Diagnostic[] findings =
        [
            Finding(1, "other.Save()", "outside", message: "Finding on an unchanged line"),
            Finding(2, "first.Load()", "inside", message: "Finding on a changed line")
        ];
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);

        await publisher.PublishAsync(
            Target, new PullRequestRevision(head, baseCommit, head, baseCommit, azure.Iteration),
            repository.FullName, Timeout, findings, new HashSet<string>(),
            changedLineFindings => SummaryWriter.SerializePullRequest(changedLineFindings, findings, [], new()));

        Assert.Equal(2, azure.Threads.Count);
        var summary = azure.Threads[0].Content;
        Assert.Contains("1 finding", summary);
        Assert.Contains("Finding on a changed line", summary);
        Assert.DoesNotContain("Finding on an unchanged line", summary);
        Assert.Contains("Finding on an unchanged line", SummaryWriter.Serialize(findings, SummaryFormat.Markdown));
    }

    [Fact]
    public async Task PublishesOneMergedQueryOnItsChangedCreationLineAcrossRetries()
    {
        await InitializeAsync("var query = factory.Create<IQueryObject>();\nunchanged\n");
        var aggregator = new DiagnosticAggregator();
        var roslyn = aggregator.ReadRoslyn("""
            {"schemaVersion":1,"tool":"cmf-codereview","status":"complete","findings":[
              {"RelativePath":"Review.cs","LineNumber":2,"Severity":"High","Rule":"QueryExecuteInsideLoop",
               "Description":"Query execution in a loop","CodeAnchor":"query.Execute()",
               "QueryCreation":{"Line":1,"CodeAnchor":"factory.Create<IQueryObject>()"}}
            ]}
            """, repository.FullName);
        var ai = aggregator.ReadAiReview("""
            {"comments":[{"file":"Review.cs","line":1,"type":"performance",
             "comment":"Calling `factory.Create<IQueryObject>()` inside the loop.",
             "suggestion":"The query object is built and executed for each item."}]}
            """, repository.FullName);
        var findings = aggregator.Merge(roslyn, ai).ToArray();
        Assert.Equal(2, Assert.Single(findings).StartLine);
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);

        await PublishAsync(publisher, findings);
        await PublishAsync(publisher, findings);
        await PublishAsync(publisher, roslyn.ToArray(), "cmf-codereview", "ai-code-review");

        var inline = Assert.Single(azure.Writes, write => write.Body?["threadContext"] is not null);
        Assert.Equal(1, inline.Body!["threadContext"]!["rightFileStart"]!["line"]!.GetValue<int>());
        Assert.Contains("cmf-codereview/QueryExecuteInsideLoop, ai-code-review/ai-performance",
            inline.Body["comments"]![0]!["content"]!.GetValue<string>());
        Assert.Equal("active", azure.Threads[1].Status);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("fixed")]
    public async Task DoesNotEditOrReopenIfTheCurrentFindingIsOutsideTheDiff(string status)
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var first = Finding(2, "first.Load()", "first");
        await PublishAsync(publisher, [first]);
        azure.Threads[1] = azure.Threads[1] with { Status = status };

        var offDiff = Finding(1, "first.Load()", "moved", message: "Different explanation");
        await PublishAsync(publisher, [offDiff], "cmf-codereview");

        Assert.Equal(2, azure.Writes.Count);
        Assert.Equal(status, azure.Threads[1].Status);
    }

    [Fact]
    public async Task KeepsMissingFindingOpenWhenItsTrackedLineLeavesTheDiff()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        await PublishAsync(publisher, [Finding(2, "first.Load()", "first")]);
        await CommitSourceAsync("unchanged\n");

        await PublishAsync(publisher, [], "cmf-codereview");

        Assert.Equal("active", azure.Threads[1].Status);
        Assert.Equal(2, azure.Writes.Count);
    }

    [Fact]
    public async Task KeepsAnOffDiffThreadUnchangedWhenItsFindingReturnsOnAChangedLine()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        await PublishAsync(publisher, [Finding(2, "first.Load()", "first")]);
        azure.Threads[1].Location!["rightFileStart"]!["line"] = 1;

        await PublishAsync(publisher, [Finding(2, "first.Load()", "first", message: "Updated")], "cmf-codereview");

        Assert.Equal(2, azure.Writes.Count);
        Assert.Equal("active", azure.Threads[1].Status);
    }

    [Fact]
    public async Task PublishesInlineCommentUsingAChangeFromTheNextPage()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        azure.ChangesPage = query => query.Contains("$skip=0", StringComparison.Ordinal)
            ? JsonNode.Parse("""
                {"changeEntries":[{"changeTrackingId":5,"item":{"path":"/Other.cs"}}],"nextSkip":100,"nextTop":75}
                """)!
            : JsonNode.Parse("""
                {"changeEntries":[{"changeTrackingId":9,"item":{"path":"/Review.cs"}}],"nextSkip":0,"nextTop":0}
                """)!;
        using var http = new HttpClient(azure);

        await PublishAsync(new AzureDevOpsCommentPublisher(http), [Finding(2, "first.Load()", "first")]);

        Assert.Equal(2, azure.ChangeQueries.Count);
        Assert.Contains("$skip=100", azure.ChangeQueries[1]);
        Assert.Contains("$top=75", azure.ChangeQueries[1]);
        var inline = Assert.Single(azure.Writes, write => write.Body?["threadContext"] is not null);
        Assert.Equal(9, inline.Body!["pullRequestThreadContext"]!["changeTrackingId"]!.GetValue<int>());
    }

    [Fact]
    public async Task RejectsBrokenContinuationBeforeWritingComments()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        azure.ChangesPage = _ => JsonNode.Parse("""
            {"changeEntries":[{"changeTrackingId":9,"item":{"path":"/Review.cs"}}],"nextSkip":0,"nextTop":75}
            """)!;
        using var http = new HttpClient(azure);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PublishAsync(new AzureDevOpsCommentPublisher(http), [Finding(2, "first.Load()", "first")]));

        Assert.Contains("invalid iteration changes continuation", error.Message);
        Assert.Empty(azure.Writes);
    }

    [Fact]
    public async Task PublishesFindingsWithoutAColumnAtAValidInlineOffset()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        var finding = new Diagnostic("ai-code-review", "ai-bug", "AI", DiagnosticLevel.Error,
            "Review.cs", 2, null, null, "bug");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);

        await PublishAsync(publisher, [finding]);

        var inline = Assert.Single(azure.Writes, write => write.Body?["threadContext"] is not null);
        Assert.Equal(1, inline.Body!["threadContext"]!["rightFileStart"]!["offset"]!.GetValue<int>());
    }

    [Fact]
    public async Task UpdatesSameThreadWhenFindingMovesAndReopensIfItReturns()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        await PublishAsync(publisher, [Finding(2, "first.Load()", "first")]);

        await CommitSourceAsync("unchanged\n\nfirst.Load();\n");
        await PublishAsync(publisher, [Finding(3, "first.Load()", "moved", message: "Updated explanation")]);
        await PublishAsync(publisher, [], "cmf-codereview");
        await PublishAsync(publisher, [Finding(3, "first.Load()", "moved")]);

        Assert.Equal(2, azure.Writes.Count(write => write.Method == HttpMethod.Post));
        Assert.Contains(azure.Writes, write => write.Path.EndsWith("/threads/2/comments/1") &&
            write.Body?["content"]?.GetValue<string>().Contains("Updated explanation", StringComparison.Ordinal) == true);
        Assert.Contains(azure.Writes, write => write.Path.EndsWith("/threads/2") &&
            write.Body?["status"]?.GetValue<string>() == "fixed");
        Assert.Equal("active", azure.Threads[1].Status);
    }

    [Fact]
    public async Task ResolvesOnlyWhenAllPreviousOriginsCompletedAndLeavesHumanCommentsAlone()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var roslyn = Finding(2, "first.Load()", "first");
        var ai = new Diagnostic("ai-code-review", "ai-performance", "AI", DiagnosticLevel.Warning,
            "Review.cs", 2, null, null, "ai");
        var combined = roslyn with { Origins = [.. roslyn.Origins, .. ai.Origins] };
        await PublishAsync(publisher, [combined]);
        var comment = azure.Threads[1].Content;
        azure.Threads.Add(new Thread(3, "active", comment, "human"));
        azure.Threads.Add(new Thread(4, "active", "A human comment with a marker in the middle " + comment, "bot"));
        await PublishAsync(publisher, [roslyn], "cmf-codereview");
        await PublishAsync(publisher, [], "cmf-codereview");
        await PublishAsync(publisher, [], "cmf-codereview", "ai-code-review");
        Assert.All(azure.Threads.Skip(1), thread => Assert.Equal("active", thread.Status));

        await CommitSourceAsync("unchanged\nrepaired.Load();\n");
        await PublishAsync(publisher, [], "cmf-codereview");
        Assert.All(azure.Threads.Skip(1), thread => Assert.Equal("active", thread.Status));
        await PublishAsync(publisher, [], "cmf-codereview", "ai-code-review");

        Assert.Equal("fixed", azure.Threads[1].Status);
        Assert.Equal("active", azure.Threads[2].Status);
        Assert.Equal("active", azure.Threads[3].Status);
        Assert.Single(azure.Writes, write => write.Body?["status"]?.GetValue<string>() == "fixed");
    }

    [Fact]
    public async Task KeepsMissingAiFindingOpenOnTheSameSourceCommitAcrossIterations()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var ai = new Diagnostic("ai-code-review", "ai-bug", "The first item can be null.", DiagnosticLevel.Error,
            "Review.cs", 2, null, null, "ai");
        await PublishAsync(publisher, [ai]);

        azure.Iteration++;
        await PublishAsync(publisher, [], "ai-code-review");

        Assert.Equal("active", azure.Threads[1].Status);
        Assert.DoesNotContain(azure.Writes, write => write.Body?["status"]?.GetValue<string>() == "fixed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolvesOnlyTheAiDiscussionWhoseLineChangedAfterUnrelatedCommits(bool legacyLocation)
    {
        const string original = "unchanged\n  first.Load();\nsecond.Load();\ntail();\n";
        await InitializeAsync(original);
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var first = new Diagnostic("ai-code-review", "ai-performance", "First load can be avoided.",
            DiagnosticLevel.Warning, "Review.cs", 2, null, null, "ai-first");
        var second = new Diagnostic("ai-code-review", "ai-performance", "Second load can be avoided.",
            DiagnosticLevel.Warning, "Review.cs", 3, null, null, "ai-second");
        await PublishAsync(publisher, [first, second]);
        if (legacyLocation)
        {
            foreach (var index in new[] { 1, 2 })
            {
                azure.Threads[index] = WithoutMetadata(azure.Threads[index], "observedPath", "observedLine");
            }
        }

        File.WriteAllText(Path.Combine(repository.FullName, "Other.cs"), "unrelated();\n");
        await CommitSourceAsync(original);
        await PublishAsync(publisher, [], "ai-code-review");
        Assert.All(azure.Threads.Skip(1), thread => Assert.Equal("active", thread.Status));

        await CommitSourceAsync("unchanged\n  first.Load();\nsecond.Load();\nnewTail();\n");
        await PublishAsync(publisher, [], "ai-code-review");
        Assert.All(azure.Threads.Skip(1), thread => Assert.Equal("active", thread.Status));

        await CommitSourceAsync("unchanged\n    first.Load();\nsecond.Load();\nnewTail();\n");
        await PublishAsync(publisher, [], "ai-code-review");
        Assert.All(azure.Threads.Skip(1), thread => Assert.Equal("active", thread.Status));

        await CommitSourceAsync("unchanged\n    first.ReadCached();\nsecond.Load();\nnewTail();\n");
        await PublishAsync(publisher, []);
        Assert.All(azure.Threads.Skip(1), thread => Assert.Equal("active", thread.Status));
        await PublishAsync(publisher, [], "ai-code-review");
        await PublishAsync(publisher, [], "ai-code-review");

        Assert.Equal("fixed", azure.Threads[1].Status);
        Assert.Equal("active", azure.Threads[2].Status);
        Assert.Single(azure.Writes, write => write.Body?["status"]?.GetValue<string>() == "fixed");
    }

    [Fact]
    public async Task KeepsAiDiscussionOpenWhenTheTrackedLocationFallsOutsideThePullRequestDiff()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var ai = new Diagnostic("ai-code-review", "ai-performance", "First load can be avoided.",
            DiagnosticLevel.Warning, "Review.cs", 2, null, null, "ai-first");
        await PublishAsync(publisher, [ai]);

        File.WriteAllText(Path.Combine(repository.FullName, "Other.cs"), "unrelated();\n");
        await CommitSourceAsync("unchanged\n");
        await PublishAsync(publisher, [], "ai-code-review");

        Assert.Equal("active", azure.Threads[1].Status);
        Assert.DoesNotContain(azure.Writes, write => write.Body?["status"]?.GetValue<string>() == "fixed");
    }

    [Theory]
    [InlineData(true, false, "fixed")]
    [InlineData(true, true, "active")]
    [InlineData(false, false, "active")]
    public async Task ResolvesVerifiedFileRemovalOnlyWithCompleteCoverage(bool complete, bool moved, string expected)
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        File.WriteAllText(Path.Combine(repository.FullName, "New.cs"), "new Material();\n");
        await CommitSourceAsync("unchanged\nfirst.Load();\n");
        azure.ChangesPage = _ => JsonNode.Parse("""
            {"changeEntries":[{"changeTrackingId":9,"item":{"path":"/New.cs"}}]}
            """)!;
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        await PublishAsync(publisher, [new Diagnostic("ai-code-review", "ai-bug", "Direct construction.",
            DiagnosticLevel.Error, "New.cs", 1, null, null, "new")]);
        if (moved)
        {
            await GitAsync("mv", "New.cs", "Moved.cs");
        }
        else
        {
            await GitAsync("rm", "New.cs");
        }
        await CommitSourceAsync("unchanged\nsecond.Load();\n");
        azure.ChangesPage = _ => JsonNode.Parse("""
            {"changeEntries":[{"changeTrackingId":9,"item":{"path":"/Review.cs"}}]}
            """)!;

        await PublishAsync(publisher, [], complete ? ["ai-code-review"] : []);

        Assert.Equal(expected, azure.Threads[1].Status);
    }

    [Fact]
    public async Task KeepsAiDiscussionOpenOnAnEditedFileExcludedFromVerifiedCoverage()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        await PublishAsync(publisher, [new Diagnostic("ai-code-review", "ai-bug", "Issue on first.Load.",
            DiagnosticLevel.Error, "Review.cs", 2, null, null, "first")]);
        await CommitSourceAsync("unchanged\nfirst.ReadCached();\n");

        await publisher.PublishAsync(Target, new PullRequestRevision(head, baseCommit, head, baseCommit, azure.Iteration),
            repository.FullName, Timeout, [], new HashSet<string> { "ai-code-review" }, _ => "summary",
            aiReviewedPaths: new HashSet<string> { "Other.cs" });
        Assert.Equal("active", azure.Threads[1].Status);

        await publisher.PublishAsync(Target, new PullRequestRevision(head, baseCommit, head, baseCommit, azure.Iteration),
            repository.FullName, Timeout, [], new HashSet<string> { "ai-code-review" }, _ => "summary",
            aiReviewedPaths: new HashSet<string> { "Review.cs" });
        Assert.Equal("fixed", azure.Threads[1].Status);
    }

    [Fact]
    public async Task KeepsLegacyAiThreadOpenUntilItsFindingIsObservedAgain()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var ai = new Diagnostic("ai-code-review", "ai-bug", "The first item can be null.", DiagnosticLevel.Error,
            "Review.cs", 2, null, null, "ai");
        await PublishAsync(publisher, [ai]);
        azure.Threads[1] = WithoutMetadata(azure.Threads[1], "observedSourceCommit", "observedPath", "observedLine");

        await CommitSourceAsync("unchanged\nfirst.Load();\nother.Load();\n");
        await PublishAsync(publisher, [], "ai-code-review");
        Assert.Equal("active", azure.Threads[1].Status);

        await PublishAsync(publisher, [ai], "ai-code-review");
        await PublishAsync(publisher, [], "ai-code-review");
        Assert.Equal("active", azure.Threads[1].Status);

        await CommitSourceAsync("unchanged\nother.Load();\n");
        await PublishAsync(publisher, [], "ai-code-review");
        Assert.Equal("fixed", azure.Threads[1].Status);
        Assert.Equal(2, azure.Writes.Count(write => write.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task KeepsAmbiguousOccurrencesSeparateAndDoesNotResolveTheirEarlierThread()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        await PublishAsync(publisher, [Finding(2, "first.Load()", "original")]);
        await CommitSourceAsync("unchanged\n\nfirst.Load();\nfirst.Load();\n");

        await PublishAsync(publisher, [Finding(3, "first.Load()", "new-a"), Finding(4, "first.Load()", "new-b")],
            "cmf-codereview");

        Assert.Equal(2, azure.Writes.Count);
        Assert.Equal("active", azure.Threads[1].Status);
    }

    [Fact]
    public async Task KeepsRewordedAiFindingInSummaryWhenIdentityCannotBeProven()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var old = new Diagnostic("ai-code-review", "ai-bug", "The first item can be null.", DiagnosticLevel.Error,
            "Review.cs", 2, null, null, "ai-before");
        await PublishAsync(publisher, [old]);
        var reworded = new Diagnostic("ai-code-review", "ai-bug", "Check the receiver for null before calling Load.",
            DiagnosticLevel.Error, "Review.cs", 2, null, null, "ai-after");

        await PublishAsync(publisher, [reworded], "ai-code-review");

        Assert.Equal(2, azure.Writes.Count);
        Assert.Equal("active", azure.Threads[1].Status);
    }

    [Fact]
    public async Task ClosesExistingExactDuplicatesAndKeepsOneActiveDiscussion()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var current = Finding(2, "first.Load()", "first");
        await PublishAsync(publisher, [current]);
        azure.Threads.Add(azure.Threads[1] with { Id = 3 });

        await PublishAsync(publisher, [current]);

        Assert.Equal("active", azure.Threads[1].Status);
        Assert.Equal("closed", azure.Threads[2].Status);
        Assert.Equal(2, azure.Writes.Count(write => write.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task ReconcilesAnAlreadyPublishedOrchestrationDuplicateAfterTheAiRewordsIt()
    {
        const string expression = "materialOrchestration.TrackInMaterial(item)";
        await InitializeAsync($"unchanged\n{expression};\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var roslyn = new Diagnostic("cmf-codereview", "OrchestrationSingularInsideLoop", "Per-item orchestration call",
            DiagnosticLevel.Error, "Review.cs", 2, 1, null, "roslyn", expression);
        var previousAi = new Diagnostic("ai-code-review", "ai-performance",
            $"Calling `{expression}` inside the loop makes one orchestration call per item. Batch the work.",
            DiagnosticLevel.Warning, "Review.cs", 2, null, "Use TrackInMaterials.", "ai-old");
        var independent = new Diagnostic("ai-code-review", "ai-performance", $"`{expression}` copies a large payload.",
            DiagnosticLevel.Warning, "Review.cs", 2, null, null, "ai-independent");
        await PublishAsync(publisher, [roslyn, previousAi, independent]);

        var currentAi = new Diagnostic("ai-code-review", "ai-performance", $"Calling `{expression}` inside the loop.",
            DiagnosticLevel.Warning, "Review.cs", 2, null, "Use TrackInMaterials.", "ai-new");
        var findings = new DiagnosticAggregator().Merge([roslyn, currentAi, independent]);
        await PublishAsync(publisher, findings.ToArray(), "cmf-codereview", "ai-code-review");

        Assert.Equal("active", azure.Threads[1].Status);
        Assert.Contains("cmf-codereview/OrchestrationSingularInsideLoop, ai-code-review/ai-performance", azure.Threads[1].Content);
        Assert.Equal("closed", azure.Threads[2].Status);
        Assert.Equal("active", azure.Threads[3].Status);
        Assert.Equal(4, azure.Writes.Count(write => write.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task ReconcilesAnOldDepthDuplicateAndKeepsTheLoopThreadOpen()
    {
        const string expression = "entry.Load(levelsToLoad: 3)";
        await InitializeAsync($"unchanged\n{expression};\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var depth = new Diagnostic("cmf-codereview", "LevelsToLoadGreaterThanOne", "Load uses levelsToLoad 3.",
            DiagnosticLevel.Error, "Review.cs", 2, null, null, "depth", expression);
        var loop = Finding(2, expression, "loop");
        var oldAi = new Diagnostic("ai-code-review", "ai-performance", $"`{expression}` loads three relation levels.",
            DiagnosticLevel.Warning, "Review.cs", 2, null, "Load with levelsToLoad 1 or lower.", "depth-old");
        await PublishAsync(publisher, [depth, loop, oldAi]);

        var currentAi = new Diagnostic("ai-code-review", "ai-performance", $"`{expression}` uses a load depth greater than one.",
            DiagnosticLevel.Warning, "Review.cs", 2, null, null, "depth-new");
        var findings = new DiagnosticAggregator().Merge([depth, loop, currentAi]);
        await PublishAsync(publisher, findings.ToArray(), "cmf-codereview", "ai-code-review");

        Assert.Equal("active", azure.Threads[1].Status);
        Assert.Contains("LevelsToLoadGreaterThanOne, ai-code-review/ai-performance", azure.Threads[1].Content);
        Assert.Equal("active", azure.Threads[2].Status);
        Assert.Contains("**cmf-codereview/LoadInsideLoop**", azure.Threads[2].Content);
        Assert.Equal("closed", azure.Threads[3].Status);
        Assert.Equal(4, azure.Writes.Count(write => write.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task RejectsStaleAnalysisBeforePosting()
    {
        await InitializeAsync("unchanged\nfirst.Load();\n");
        using var http = new HttpClient(azure);
        var publisher = new AzureDevOpsCommentPublisher(http);
        var oldRevision = await publisher.GetRevisionAsync(Target, CancellationToken.None);
        await CommitSourceAsync("unchanged\nsecond.Load();\n");

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
            Target, oldRevision, repository.FullName, Timeout, [], new HashSet<string>(), _ => "summary"));

        Assert.Empty(azure.Writes);
    }

    private Task PublishAsync(AzureDevOpsCommentPublisher publisher, Diagnostic[] diagnostics, params string[] complete) =>
        publisher.PublishAsync(Target, new PullRequestRevision(head, baseCommit, head, baseCommit, azure.Iteration),
            repository.FullName, Timeout, diagnostics, complete.ToHashSet(StringComparer.Ordinal), _ => "summary");

    private static Thread WithoutMetadata(Thread thread, params string[] properties)
    {
        var content = thread.Content;
        var start = content.IndexOf("v2:", StringComparison.Ordinal) + "v2:".Length;
        var end = content.IndexOf(" -->", start, StringComparison.Ordinal);
        var metadata = JsonNode.Parse(Convert.FromBase64String(content[start..end]))!.AsObject();
        foreach (var property in properties)
        {
            Assert.True(metadata.Remove(property));
        }
        return thread with
        {
            Content = content[..start] + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(metadata)) + content[end..]
        };
    }

    private async Task InitializeAsync(string source)
    {
        await GitAsync("init");
        File.WriteAllText(Path.Combine(repository.FullName, "Review.cs"), "unchanged\n");
        await GitAsync("add", ".");
        await CommitAsync();
        baseCommit = await HeadAsync();
        azure.Base = baseCommit;
        await CommitSourceAsync(source);
    }

    private async Task CommitSourceAsync(string source)
    {
        File.WriteAllText(Path.Combine(repository.FullName, "Review.cs"), source);
        await GitAsync("add", ".");
        await CommitAsync();
        head = await HeadAsync();
        azure.Head = head;
        azure.Iteration++;
    }

    private static Diagnostic Finding(int line, string expression, string fingerprint, int column = 1, string message = "Issue") =>
        new("cmf-codereview", "LoadInsideLoop", message, DiagnosticLevel.Error, "Review.cs", line, column, null, fingerprint, expression);

    private Task CommitAsync() => GitAsync("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
        "-c", "commit.gpgSign=false", "commit", "-m", "Test");

    private async Task<string> HeadAsync() => (await GitAsync("rev-parse", "HEAD")).Trim();

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await git.RunAsync("git", args, repository.FullName, Timeout);
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOutput;
    }

    public void Dispose()
    {
        foreach (var file in repository.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.IsReadOnly = false;
        }
        repository.Delete(recursive: true);
    }

    private sealed record Write(HttpMethod Method, string Path, JsonNode? Body);

    private sealed record Thread(int Id, string Status, string Content, string Author = "bot", JsonNode? Location = null);

    private sealed class FakeAzureDevOps : HttpMessageHandler
    {
        public string Base { get; set; } = "";
        public string Head { get; set; } = "";
        public int Iteration { get; set; }
        public string Status { get; set; } = "active";
        public string? MergeSource { get; set; }
        public string? IterationTarget { get; set; }
        public List<Write> Writes { get; } = [];
        public List<Thread> Threads { get; } = [];
        public List<string> ChangeQueries { get; } = [];
        public Func<string, JsonNode>? ChangesPage { get; set; }
        public AuthenticationHeaderValue? LastAuthorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorization = request.Headers.Authorization;
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path.EndsWith("/connectionData"))
                {
                    return Reply(new { authorizedUser = new { id = "bot" } });
                }
                if (path.EndsWith("/threads"))
                {
                    return Reply(new { value = Threads.Select(thread => new
                        {
                            id = thread.Id, status = thread.Status, threadContext = thread.Location,
                            comments = new[] { new { id = 1, parentCommentId = 0, content = thread.Content, author = new { id = thread.Author } } }
                        })
                    });
                }
                if (path.EndsWith("/changes"))
                {
                    var query = request.RequestUri.Query;
                    ChangeQueries.Add(query);
                    if (ChangesPage is not null)
                    {
                        return Reply(ChangesPage(query));
                    }
                    return Reply(new { changeEntries = new[] { new { changeTrackingId = 9, item = new { path = "/Review.cs" } } } });
                }
                if (path.EndsWith("/iterations"))
                {
                    return Reply(new { value = new[] { new
                        {
                            id = Iteration, sourceRefCommit = new { commitId = Head },
                            targetRefCommit = new { commitId = IterationTarget ?? Base },
                            commonRefCommit = new { commitId = Base }
                        } }
                    });
                }
                if (path.EndsWith("/pullRequests/42"))
                {
                    return Reply(new
                    {
                        status = Status, supportsIterations = true, lastMergeCommit = new { commitId = Head },
                        lastMergeSourceCommit = new { commitId = MergeSource ?? Head }, lastMergeTargetCommit = new { commitId = Base }
                    });
                }
                throw new InvalidOperationException(path);
            }

            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            Writes.Add(new Write(request.Method, path, body));
            if (request.Method == HttpMethod.Post)
            {
                Threads.Add(new Thread(Threads.Count + 1, body["status"]!.GetValue<string>(), body["comments"]![0]!["content"]!.GetValue<string>(),
                    Location: body["threadContext"]?.DeepClone()));
            }
            else
            {
                var parts = path.Split('/');
                var index = Threads.FindIndex(thread => thread.Id == int.Parse(path.EndsWith("/comments/1") ? parts[^3] : parts[^1]));
                Threads[index] = path.EndsWith("/comments/1")
                    ? Threads[index] with { Content = body["content"]!.GetValue<string>() }
                    : Threads[index] with { Status = body["status"]!.GetValue<string>() };
            }
            return Reply(new { });
        }

        private static HttpResponseMessage Reply(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
    }
}
