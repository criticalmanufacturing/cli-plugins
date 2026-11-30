namespace Cmf.Cli.Plugin.CodeReview.Models;

/// <summary>
/// A direct edge from one Action Group candidate name to its configured nested names.
/// Multi-hop reachability is computed by the catalog.
/// </summary>
public class NestedActionGroupEdge
{
    public string? Outer { get; set; }
    public List<string> Nested { get; set; } = new();
    /// <summary>Optional user note. Not used to resolve edges.</summary>
    public string? Comment { get; set; }
}
