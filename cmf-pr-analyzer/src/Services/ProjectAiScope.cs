using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

internal sealed record ProjectAiScope(string[] Exclusions, string Source, string Sha256)
{
    internal const string FileName = ".cmf-pr-analyzer.json";
    private const int MaxBytes = 16 * 1024;
    private const int MaxRules = 256;

    internal static async Task<ProjectAiScope?> ReadLocalAsync(string root, CancellationToken cancellationToken)
    {
        var path = Path.Combine(root, FileName);
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new InvalidDataException($"Expected a regular {FileName} file.");
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        if (new FileInfo(path).Length > MaxBytes)
        {
            throw new InvalidDataException($"{FileName} exceeds 16 KiB.");
        }
        return Parse(await File.ReadAllTextAsync(path, new UTF8Encoding(false, true), cancellationToken), "working tree");
    }

    // Always use the pinned target, even on a merge checkout or when the source branch edits the rules.
    internal static async Task<ProjectAiScope?> ReadTargetAsync(HttpClient client, PullRequestTarget target,
        PullRequestRevision revision, CancellationToken cancellationToken)
    {
        var url = $"{target.RepositoryEndpoint}/items?path=/{FileName}&versionDescriptor.versionType=commit" +
            $"&versionDescriptor.version={revision.Target}&includeContent=true&%24format=json";
        using var request = AzureDevOpsCommentPublisher.CreateRequest(target, HttpMethod.Get, url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }

        // Bound the JSON envelope as well as the decoded config. Never print the Azure response.
        await response.Content.LoadIntoBufferAsync(256 * 1024);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        var item = document.RootElement;
        if (response.StatusCode == HttpStatusCode.NotFound &&
            item.TryGetProperty("typeKey", out var error) && error.GetString() == "GitItemNotFoundException")
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        if (!item.TryGetProperty("path", out var path) || path.GetString() != "/" + FileName ||
            !item.TryGetProperty("commitId", out var commit) ||
            !string.Equals(commit.GetString(), revision.Target, StringComparison.OrdinalIgnoreCase) ||
            !item.TryGetProperty("gitObjectType", out var type) || type.GetString() != "blob" ||
            (item.TryGetProperty("isSymLink", out var link) && link.GetBoolean()) ||
            !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException($"Could not verify {FileName} at the target commit.");
        }
        return Parse(content.GetString()!, revision.Target);
    }

    private static ProjectAiScope Parse(string json, string source)
    {
        json = json.TrimStart('\uFEFF');
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            throw new InvalidDataException($"{FileName} exceeds 16 KiB.");
        }
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
            !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != 1 ||
            !root.TryGetProperty("ai", out var ai) || ai.ValueKind != JsonValueKind.Object ||
            ai.EnumerateObject().Count() != 1 || !ai.TryGetProperty("exclude", out var rules) ||
            rules.ValueKind != JsonValueKind.Array || rules.GetArrayLength() > MaxRules)
        {
            throw new InvalidDataException($"Expected {FileName} version 1 with only ai.exclude (up to {MaxRules} paths).");
        }

        var paths = rules.EnumerateArray().Select(rule => rule.ValueKind == JsonValueKind.String
                ? Normalize(rule.GetString()!)
                : throw new InvalidDataException("Each ai.exclude entry must be a string."))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (JsonSerializer.Serialize(paths).Length > MaxBytes)
        {
            throw new InvalidDataException($"The encoded {FileName} paths exceed 16 KiB.");
        }
        return new ProjectAiScope(paths, source, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
    }

    internal static string Normalize(string value)
    {
        var path = value.Trim().Replace('\\', '/');
        var parts = path.EndsWith('/') ? path[..^1].Split('/') : path.Split('/');
        if (parts.Any(part => part is "" or "." or "..") || path.StartsWith('!') ||
            value.Any(character => char.IsControl(character) || character is ':' or '*' or '?' or '[' or ']'))
        {
            throw new ArgumentException("Expected a literal file name or repository-relative path. Add a trailing slash for directories.");
        }
        return path;
    }
}
