using System.Reflection;
using System.Text.Json;
using Cmf.Cli.Plugin.CodeReview.Models;

namespace Cmf.Cli.Plugin.CodeReview;

/// <summary>
/// Resolves configured nested Action Group edges. Repository overrides replace entries with the
/// same outer key or extend the embedded defaults. Static reachability does not prove runtime activity.
/// </summary>
public static class NestedActionGroupCatalog
{
    private const string EmbeddedResourceName = "Cmf.Cli.Plugin.CodeReview.Data.nested-action-groups.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>The shipped default edges, embedded in the assembly so they always travel with a published build.</summary>
    public static List<NestedActionGroupEdge> LoadDefaults()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{EmbeddedResourceName}' not found.");

        return JsonSerializer.Deserialize<List<NestedActionGroupEdge>>(stream, SerializerOptions) ?? new();
    }

    /// <summary>
    /// Merges the shipped defaults with a project's overrides: an override entry replaces the default
    /// entry for the same <see cref="NestedActionGroupEdge.Outer"/> (a correction), or is added as a new
    /// entry otherwise (an extension). Entries with a null/blank <see cref="NestedActionGroupEdge.Outer"/>
    /// are skipped.
    /// </summary>
    public static Dictionary<string, List<string>> BuildEdgeMap(
        IEnumerable<NestedActionGroupEdge> defaults, IEnumerable<NestedActionGroupEdge>? overrides = null)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var edge in defaults)
        {
            if (!string.IsNullOrWhiteSpace(edge.Outer))
            {
                map[edge.Outer] = edge.Nested;
            }
        }

        foreach (var edge in overrides ?? Enumerable.Empty<NestedActionGroupEdge>())
        {
            if (!string.IsNullOrWhiteSpace(edge.Outer))
            {
                map[edge.Outer] = edge.Nested;
            }
        }

        return map;
    }

    /// <summary>
    /// Returns transitively reachable names in breadth-first order, excluding cycles and duplicates.
    /// </summary>
    public static List<string> ResolveTransitiveTriggered(string candidateMethodName, IReadOnlyDictionary<string, List<string>> edgeMap)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { candidateMethodName };
        var result = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(candidateMethodName);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!edgeMap.TryGetValue(current, out var nestedNames))
            {
                continue;
            }

            foreach (var nested in nestedNames)
            {
                if (!visited.Add(nested))
                {
                    continue;
                }

                result.Add(nested);
                queue.Enqueue(nested);
            }
        }

        return result;
    }
}
