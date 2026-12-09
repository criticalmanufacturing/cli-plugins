using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class AzureDevOpsReportAttachmentsTests
{
    private static readonly PullRequestTarget Target = new("https://example.test/team", "Project", "Repo", "42", "test-token", "Bearer");

    [Fact]
    public async Task AttachesBothReportsOncePerCommitAndRefreshesChangedReports()
    {
        var root = Directory.CreateTempSubdirectory("cmf-pr-work-item-");
        try
        {
            var sarif = Path.Combine(root.FullName, "results.sarif");
            var html = Path.Combine(root.FullName, "results.html");
            await File.WriteAllTextAsync(sarif, "SARIF fixture");
            await File.WriteAllTextAsync(html, "HTML fixture");
            var azure = new WorkItemsHandler([7, 8]);
            using var http = new HttpClient(azure);
            var publisher = new AzureDevOpsReportAttachments(http, TextWriter.Null);
            var source = new string('a', 40);
            await publisher.AttachAsync(Target, source, sarif, html, CancellationToken.None);
            await publisher.AttachAsync(Target, source, sarif, html, CancellationToken.None);
            Assert.Equal(2, azure.Uploads.Count);
            Assert.All(azure.Relations.Values, files =>
            {
                Assert.Equal(2, files.Count);
                Assert.All(files, file => Assert.Contains(source, file!["attributes"]!["comment"]!.ToString()));
            });

            await File.WriteAllTextAsync(sarif, "updated SARIF");
            await publisher.AttachAsync(Target, source, sarif, html, CancellationToken.None);
            Assert.Equal(3, azure.Uploads.Count);
            Assert.All(azure.Relations.Values, files => Assert.Equal(2, files.Count));

            await publisher.AttachAsync(Target, new string('b', 40), sarif, html, CancellationToken.None);
            Assert.Equal(5, azure.Uploads.Count);
            Assert.All(azure.Relations.Values, files => Assert.Equal(4, files.Count));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MissingWorkItemsAreInformationalAndDoNotUploadReports()
    {
        var azure = new WorkItemsHandler([]);
        using var http = new HttpClient(azure);
        using var output = new StringWriter();
        await new AzureDevOpsReportAttachments(http, output)
            .AttachAsync(Target, new string('a', 40), "not-needed.sarif", "not-needed.html", CancellationToken.None);
        Assert.Contains("no linked work item", output.ToString());
        Assert.Empty(azure.Uploads);
    }

    private sealed class WorkItemsHandler(int[] ids) : HttpMessageHandler
    {
        public Dictionary<int, JsonArray> Relations { get; } = ids.ToDictionary(id => id, _ => new JsonArray());
        public List<string> Uploads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var route = request.RequestUri!.AbsolutePath;
            if (route.EndsWith("/pullRequests/42/workitems", StringComparison.Ordinal))
            {
                return Json(new { value = ids.Select(id => new { id = id.ToString() }) });
            }
            if (route.EndsWith("/attachments", StringComparison.Ordinal))
            {
                Assert.Equal("application/octet-stream", request.Content!.Headers.ContentType!.MediaType);
                Uploads.Add(await request.Content.ReadAsStringAsync(cancellationToken));
                return Json(new { url = $"https://example.test/attachment/{Uploads.Count}?{request.RequestUri.Query.TrimStart('?')}" });
            }

            var id = int.Parse(route.Split('/')[^1]);
            if (request.Method == HttpMethod.Get)
            {
                return Json(new { rev = 1, relations = Relations[id] });
            }
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("application/json-patch+json", request.Content!.Headers.ContentType!.MediaType);
            var patch = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsArray();
            Assert.Equal("/rev", patch[0]!["path"]!.ToString());
            foreach (var operation in patch.Skip(1))
            {
                if (operation!["op"]!.ToString() == "remove")
                {
                    Relations[id].RemoveAt(int.Parse(operation["path"]!.ToString().Split('/')[^1]));
                }
                else
                {
                    Relations[id].Add(operation["value"]!.DeepClone());
                }
            }
            return Json(new { });
        }

        private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }
}
