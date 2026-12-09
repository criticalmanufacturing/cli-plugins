using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public sealed class AzureDevOpsReportAttachments(HttpClient httpClient, TextWriter output)
{
    public async Task AttachAsync(PullRequestTarget target, string sourceCommit, string sarifPath, string? htmlPath,
        CancellationToken cancellationToken)
    {
        var prefix = target.CollectionUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(target.Project) + "/_apis/wit";
        var repoHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Repository)))[..12].ToLowerInvariant();
        var reportKey = $"cmf-pr-{repoHash}-{target.Id}-{sourceCommit}";
        var files = new List<(string Path, string Name)> { (sarifPath, reportKey + ".sarif") };
        if (htmlPath is not null)
        {
            files.Add((htmlPath, reportKey + ".html"));
        }
        var uploads = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            using var references = await ReadAsync(target, target.Endpoint + "/workitems", cancellationToken);
            var root = references.RootElement;
            var entries = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("value");
            var workItems = entries.EnumerateArray().Select(entry => entry.GetProperty("id").ToString())
                .Where(id => int.TryParse(id, out var value) && value > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (workItems.Length == 0)
            {
                output.WriteLine($"PR #{target.Id} has no linked work item. The review reports remain available as build artifacts.");
                return;
            }

            var reports = files.Select(file =>
            {
                using var content = File.OpenRead(file.Path);
                var fingerprint = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
                return new ReportFile(file.Path, file.Name, $"{Description(file.Name, sourceCommit)} SHA-256 {fingerprint}");
            }).ToArray();
            foreach (var id in workItems)
            {
                try
                {
                    await LinkReportsAsync(target, $"{prefix}/workitems/{id}", prefix, reports, uploads,
                        cancellationToken);
                    output.WriteLine($"Review reports available on work item #{id} for {sourceCommit}.");
                }
                catch (Exception exception) when (IsAttachmentFailure(exception, cancellationToken))
                {
                    output.WriteLine($"Could not attach the review reports to work item #{id}. Check the job's work item permissions.");
                }
            }
        }
        catch (Exception exception) when (IsAttachmentFailure(exception, cancellationToken))
        {
            output.WriteLine($"Could not read the work items linked to PR #{target.Id}. The review reports remain available as build artifacts.");
        }
    }

    private async Task LinkReportsAsync(PullRequestTarget target, string workItemUrl, string prefix,
        IReadOnlyList<ReportFile> files, Dictionary<string, string> uploads,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var item = await ReadAsync(target, workItemUrl + "?$expand=relations", cancellationToken);
            var root = item.RootElement;
            var existing = ReadAttachments(root);
            var remove = new List<int>();
            var add = new List<object>();
            foreach (var file in files)
            {
                var sameName = existing.Where(item => item.Name == file.Name ||
                    item.Comment?.Contains($"({file.Name})", StringComparison.Ordinal) == true).ToArray();
                var current = sameName.FirstOrDefault(item => item.Comment == file.Description);
                remove.AddRange(sameName.Where(item => item != current).Select(item => item.Index));
                if (current is not null)
                {
                    continue;
                }
                if (!uploads.TryGetValue(file.Name, out var url))
                {
                    url = await UploadAsync(target, prefix, file.Path, file.Name, cancellationToken);
                    uploads.Add(file.Name, url);
                }
                add.Add(new { op = "add", path = "/relations/-", value = new
                {
                    rel = "AttachedFile", url, attributes = new { comment = file.Description }
                } });
            }
            if (remove.Count == 0 && add.Count == 0)
            {
                return;
            }

            var patch = new List<object> { new { op = "test", path = "/rev", value = root.GetProperty("rev").GetInt32() } };
            patch.AddRange(remove.Distinct().OrderDescending().Select(index => new { op = "remove", path = $"/relations/{index}" }));
            patch.AddRange(add);

            using var request = AzureDevOpsCommentPublisher.CreateRequest(target, HttpMethod.Patch, workItemUrl);
            request.Content = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json");
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return;
            }
            if (response.StatusCode is not (HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.BadRequest))
            {
                response.EnsureSuccessStatusCode();
            }
        }
        throw new InvalidOperationException("The Azure DevOps work item could not be updated.");
    }

    private async Task<string> UploadAsync(PullRequestTarget target, string prefix, string path, string name,
        CancellationToken cancellationToken)
    {
        using var request = AzureDevOpsCommentPublisher.CreateRequest(target, HttpMethod.Post,
            $"{prefix}/attachments?fileName={Uri.EscapeDataString(name)}");
        request.Content = new StreamContent(File.OpenRead(path));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return result.RootElement.GetProperty("url").GetString()
            ?? throw new InvalidOperationException("Azure DevOps did not return an attachment URL.");
    }

    private async Task<JsonDocument> ReadAsync(PullRequestTarget target, string url, CancellationToken cancellationToken)
    {
        using var request = AzureDevOpsCommentPublisher.CreateRequest(target, HttpMethod.Get, url);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private static string Description(string name, string commit) => $"CMF review for source commit {commit} ({name})";

    private static ExistingAttachment[] ReadAttachments(JsonElement item) =>
        item.TryGetProperty("relations", out var relations) && relations.ValueKind == JsonValueKind.Array
            ? relations.EnumerateArray().Select((relation, index) => (relation, index))
                .Where(entry => Attribute(entry.relation, "rel") == "AttachedFile")
                .Select(entry =>
                {
                    entry.relation.TryGetProperty("attributes", out var attributes);
                    return new ExistingAttachment(entry.index, Attribute(attributes, "name"), Attribute(attributes, "comment"));
                }).ToArray()
            : [];

    private static string? Attribute(JsonElement attributes, string name) =>
        attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsAttachmentFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or JsonException or InvalidOperationException or IOException or
            UnauthorizedAccessException or KeyNotFoundException or FormatException ||
        exception is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private sealed record ReportFile(string Path, string Name, string Description);
    private sealed record ExistingAttachment(int Index, string? Name, string? Comment);
}
