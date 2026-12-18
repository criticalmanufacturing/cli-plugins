using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class ProjectAiScopeTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cmf-ai-scope-");
    private string FilePath => Path.Combine(root.FullName, ProjectAiScope.FileName);
    private const string Rules = """{"version":1,"ai":{"exclude":[".agents/skills/","Docs\\generated/","docs/generated/","thing.json"]}}""";
    private static readonly PullRequestTarget Target = new("https://example.invalid/collection", "My Project", "repo", "42", "fixture", "Bearer");
    private static readonly PullRequestRevision Revision = new(new string('a', 40), new string('b', 40), new string('c', 40), new string('d', 40), 5);

    [Fact]
    public async Task LocalRulesAreOptionalNormalizedAndDeduplicated()
    {
        Assert.Null(await ProjectAiScope.ReadLocalAsync(root.FullName, default));
        await File.WriteAllTextAsync(FilePath, Rules);
        var scope = await ProjectAiScope.ReadLocalAsync(root.FullName, default);
        Assert.NotNull(scope);
        Assert.Equal(new[] { ".agents/skills/", "Docs/generated/", "thing.json" }, scope.Exclusions);
        Assert.Equal(64, scope.Sha256.Length);
        Assert.Equal("working tree", scope.Source);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"version":2,"ai":{"exclude":[]}}""")]
    [InlineData("""{"version":1,"ai":{"exclude":[],"model":"other"}}""")]
    [InlineData("""{"version":1,"version":1,"ai":{"exclude":[]}}""")]
    [InlineData("""{"version":1,"ai":{"exclude":[],"exclude":["all"]}}""")]
    [InlineData("""{"version":1,"ai":{"exclude":"Tools/"}}""")]
    [InlineData("""{"version":1,"ai":{"exclude":[null]}}""")]
    public async Task RejectsUnknownAndAmbiguousConfiguration(string json)
    {
        await File.WriteAllTextAsync(FilePath, json);
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectAiScope.ReadLocalAsync(root.FullName, default));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("  ")]
    [InlineData("**/*.cs")]
    [InlineData("C:\\src")]
    [InlineData("/root")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("!src/")]
    [InlineData("build//")]
    [InlineData("token\n")]
    public void RejectsUnsupportedPaths(string value) =>
        Assert.Throws<ArgumentException>(() => ProjectAiScope.Normalize(value));

    [Fact]
    public async Task RejectsOversizedFilesAndRuleLists()
    {
        await File.WriteAllTextAsync(FilePath, new string(' ', 16385));
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectAiScope.ReadLocalAsync(root.FullName, default));
        await File.WriteAllTextAsync(FilePath, JsonSerializer.Serialize(new
        {
            version = 1, ai = new { exclude = Enumerable.Repeat("x", 257) }
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectAiScope.ReadLocalAsync(root.FullName, default));
    }

    [Fact]
    public async Task ReadsOnlyThePinnedTargetEvenWhenCheckoutChangesRules()
    {
        await File.WriteAllTextAsync(FilePath, "invalid source config");
        using var client = Client(HttpStatusCode.OK, new
        {
            path = "/" + ProjectAiScope.FileName, commitId = Revision.Target, gitObjectType = "blob", content = Rules
        });
        var scope = await ProjectAiScope.ReadTargetAsync(client, Target, Revision, default);
        Assert.Equal(Revision.Target, scope!.Source);
        Assert.Equal(3, scope.Exclusions.Length);
    }

    [Fact]
    public async Task OnlyAnExplicitMissingGitItemFallsBackToCentralRules()
    {
        using var missing = Client(HttpStatusCode.NotFound, new { typeKey = "GitItemNotFoundException" });
        Assert.Null(await ProjectAiScope.ReadTargetAsync(missing, Target, Revision, default));
        foreach (var code in new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable })
        {
            using var error = Client(code, new { typeKey = "OtherError" });
            await Assert.ThrowsAsync<HttpRequestException>(() => ProjectAiScope.ReadTargetAsync(error, Target, Revision, default));
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RejectsLinksAndUnverifiedCommits(bool link, bool wrongCommit)
    {
        using var client = Client(HttpStatusCode.OK, new
        {
            path = "/" + ProjectAiScope.FileName, commitId = wrongCommit ? Revision.Source : Revision.Target,
            gitObjectType = "blob", isSymLink = link, content = Rules
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectAiScope.ReadTargetAsync(client, Target, Revision, default));
    }

    private static HttpClient Client(HttpStatusCode status, object payload) => new(new Handler(status, payload));

    private sealed class Handler(HttpStatusCode status, object payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("/collection/My%20Project/_apis/git/repositories/repo/items", request.RequestUri!.AbsolutePath);
            Assert.Contains("path=/.cmf-pr-analyzer.json", request.RequestUri.Query);
            Assert.Contains("versionDescriptor.versionType=commit", request.RequestUri.Query);
            Assert.Contains($"versionDescriptor.version={Revision.Target}", request.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(payload) });
        }
    }

    public void Dispose() => root.Delete(true);
}
