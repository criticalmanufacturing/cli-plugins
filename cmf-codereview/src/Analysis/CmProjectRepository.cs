using System.Collections.Concurrent;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cmf.Cli.Plugin.CodeReview;

/// <summary>Shared project compilation for semantic rules. Dependencies are read without execution.</summary>
public sealed class CmProjectRepository(string repositoryRoot, CodeReviewFileCache cache)
{
    private readonly ConcurrentDictionary<string, Lazy<CmProjectCompilation>> _projects = new(StringComparer.OrdinalIgnoreCase);

    public CmProjectCompilation? ForFile(string file)
    {
        var root = Path.GetFullPath(repositoryRoot);
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(file)!); directory is not null; directory = directory.Parent)
        {
            var projects = directory.GetFiles("*.csproj");
            // Do not guess which of multiple projects owns this file.
            if (projects.Length > 1) return null;
            if (projects.Length == 1)
                return _projects.GetOrAdd(projects[0].FullName, p => new Lazy<CmProjectCompilation>(() => Build(p))).Value;
            if (directory.FullName.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    private CmProjectCompilation Build(string project)
    {
        var paths = Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")
            .ToDictionary(p => Path.GetFileName(p)!, p => p, StringComparer.OrdinalIgnoreCase);
        // Prefer runtime references over older facade assets to avoid conflicting identities.
        var runtimeFiles = paths.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var trees = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddReference(string path)
        {
            if (!runtimeFiles.Contains(Path.GetFileName(path))) paths[Path.GetFileName(path)] = path;
        }
        void Visit(string path)
        {
            path = Path.GetFullPath(path);
            if (!visited.Add(path)) return;
            var directory = Path.GetDirectoryName(path)!;
            try
            {
                var xml = XDocument.Load(path);
                foreach (var file in SourceFiles(directory))
                {
                    var syntax = cache.Get(file);
                    trees.TryAdd(file, syntax.Root.SyntaxTree);
                }
                var assets = Path.Combine(directory, "obj", "project.assets.json");
                if (File.Exists(assets))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(assets));
                    var json = document.RootElement;
                    if (json.TryGetProperty("targets", out var targets) && json.TryGetProperty("libraries", out var libraries) &&
                        json.TryGetProperty("packageFolders", out var folders))
                    {
                        var target = targets.EnumerateObject().FirstOrDefault(t => !t.Name.Contains('/'));
                        if (target.Value.ValueKind == JsonValueKind.Undefined) target = targets.EnumerateObject().First();
                        foreach (var library in target.Value.EnumerateObject())
                        {
                            if (!libraries.TryGetProperty(library.Name, out var info) || !info.TryGetProperty("path", out var relative) ||
                                !info.TryGetProperty("type", out var type) || type.GetString() != "package") continue;
                            var group = library.Value.TryGetProperty("compile", out var compile) ? compile :
                                library.Value.TryGetProperty("runtime", out var runtime) ? runtime : default;
                            if (group.ValueKind != JsonValueKind.Object) continue;
                            foreach (var asset in group.EnumerateObject().Where(a => a.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                            {
                                var found = folders.EnumerateObject().Select(f => Path.Combine(f.Name,
                                    Local(relative.GetString()!), Local(asset.Name))).FirstOrDefault(File.Exists);
                                if (found is null) continue;
                                AddReference(found);
                            }
                        }
                    }
                }
                foreach (var reference in xml.Descendants().Where(e => e.Name.LocalName == "Reference"))
                {
                    var hint = reference.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath")?.Value;
                    if (hint is null) continue;
                    var full = Path.GetFullPath(Path.Combine(directory, Local(hint)));
                    if (File.Exists(full)) AddReference(full);
                }
                foreach (var reference in xml.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                    if (reference.Attribute("Include")?.Value is { } include) Visit(Path.Combine(directory, Local(include)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Xml.XmlException or InvalidOperationException)
            { }
        }
        Visit(project);
        var references = new List<MetadataReference>();
        foreach (var assembly in paths.Values)
        {
            try
            {
                using var stream = File.OpenRead(assembly);
                using var pe = new PEReader(stream);
                if (pe.HasMetadata) references.Add(MetadataReference.CreateFromFile(assembly));
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException) { }
        }
        var compilation = CSharpCompilation.Create("CodeReviewSemanticAnalysis", trees.Values, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return new(compilation);
    }

    private static string Local(string path) => path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", ".git", "node_modules", "packages", "TestResults" };
    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs")) yield return Path.GetFullPath(file);
        foreach (var child in Directory.EnumerateDirectories(directory).Where(d => !Noise.Contains(Path.GetFileName(d))))
            foreach (var file in SourceFiles(child)) yield return file;
    }
}

public sealed record CmProjectCompilation(CSharpCompilation Compilation);
