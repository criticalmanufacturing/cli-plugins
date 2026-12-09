using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public sealed class DiagnosticAggregator
{
    private static readonly Regex CredentialLiteral = new(
        @"hard[ -]?coded|literal (?:value|credential|password|token|key|secret)|(?:stored|embedded|committed) (?:in|as) plain[ -]?text|(?:is|are) committed to (?:source control|the repository)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex CredentialName = new(
        @"password|passphrase|credential|token|secret|(?:api|private|access)[ _-]?key",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex FloatingDependency = new(
        @"floating|unpinned|unversioned|without a version|latest(?:-[\w.-]+)?|(?:not|isn't) pinned",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex PackageSpec = new(
        @"\A(?:@[a-z0-9._-]+/)?[a-z0-9._-]+(?:@[a-z0-9.^~*+<>=| -]+)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // The official scanner reports the whole line in Snippet. Only use it as an
    // occurrence anchor when it contains a single standalone expression.
    private static readonly Regex RoslynSnippetAnchor = new(
        @"\A(?:(?:var\s+@?[A-Za-z_]\w*\s*=\s*)?(?<creation>new\s+(?:@?[A-Za-z_]\w*\.)*@?[A-Za-z_]\w*\([^();{}\r\n]*\))|(?<call>(?:@?[A-Za-z_]\w*\.)+@?[A-Za-z_]\w*\([^();{}\r\n]*\)))\s*;?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public IReadOnlyList<Diagnostic> ReadRoslyn(string json, string repositoryRoot) =>
        ReadRoslynOutput(json, repositoryRoot).Findings;

    internal (IReadOnlyList<Diagnostic> Findings, AnalyzerRunStatus? Status, string? Message) ReadRoslynOutput(string json, string repositoryRoot)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var status = ReadOutputStatus(root, "cmf-codereview");
        var items = status is not null ? root.GetProperty("findings")
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Findings", out var officialFindings)
                ? officialFindings : root;
        var occurrencesWithoutColumns = new Dictionary<string, int>(StringComparer.Ordinal);
        var source = new CSharpFindingEvidence(repositoryRoot);
        var findings = items.EnumerateArray().Select(finding =>
            ReadRoslynFinding(finding, repositoryRoot, status is not null, occurrencesWithoutColumns, source)).ToArray();
        var message = status switch
        {
            AnalyzerRunStatus.Partial when HasWarning(root, "no-cmf-scan-roots") =>
                "No directories match the CMF scan scope. Run cmf-codereview scan with --roots to select folders explicitly.",
            AnalyzerRunStatus.Partial when HasWarning(root, "missing-entity-catalog") =>
                "The scanner could not load entity types. Restore the repository to enable entity-aware rules.",
            AnalyzerRunStatus.Partial => "The scanner reported incomplete coverage. Run cmf-codereview scan for details.",
            AnalyzerRunStatus.Failed => "The scanner reported an execution failure. Run cmf-codereview scan for details.",
            _ => null
        };
        return (findings, status, message);
    }

    private static Diagnostic ReadRoslynFinding(JsonElement finding, string repositoryRoot, bool versioned,
        Dictionary<string, int> occurrencesWithoutColumns, CSharpFindingEvidence source)
    {
        var rule = finding.GetProperty("Rule").GetString() ?? "cmf-codereview";
        var severity = finding.GetProperty("Severity");
        var snippet = GetString(finding, "Snippet");
        var column = GetPositiveInt(finding, "ColumnNumber");
        var codeAnchor = GetString(finding, "CodeAnchor") ?? GetSnippetAnchor(snippet, rule);
        var diagnostic = CreateDiagnostic(
            "cmf-codereview", rule, finding.GetProperty("Description").GetString() ?? "",
            MapRoslynLevel(severity),
            NormalizePath(GetString(finding, "RelativePath") ?? GetString(finding, "FilePath"), repositoryRoot),
            GetPositiveInt(finding, "LineNumber"), GetString(finding, "SuggestedFix"), column, codeAnchor) with
        {
            QueryCreation = versioned ? ReadQueryCreation(finding) : null
        };
        if (rule == "QueryExecuteInsideLoop")
        {
            var (execution, creation) = source.ReadQuery(diagnostic.Path, diagnostic.StartLine, snippet);
            diagnostic = diagnostic with
            {
                QueryExecutionAnchor = execution,
                QueryCreation = creation ?? diagnostic.QueryCreation
            };
        }
        // Keep the scanner's existing fingerprint when enriching its legacy line-only findings.
        var occurrence = codeAnchor ?? CSharpFindingEvidence.ReadOccurrence(rule, snippet);
        diagnostic = diagnostic with
        {
            CodeAnchor = occurrence,
            Origins = [diagnostic.Origins[0] with { CodeAnchor = occurrence, RoslynContext = ReadRoslynContext(finding, severity, snippet) }]
        };

        if (column is null && snippet is not null)
        {
            // The upstream array can contain distinct occurrences with identical
            // fields. Give repeats deterministic identities without guessing a column.
            var ordinal = occurrencesWithoutColumns.GetValueOrDefault(diagnostic.Fingerprint) + 1;
            occurrencesWithoutColumns[diagnostic.Fingerprint] = ordinal;
            if (ordinal > 1)
            {
                var fingerprint = HashFingerprint(FormattableString.Invariant($"{diagnostic.Fingerprint}:{ordinal}"));
                return diagnostic with
                {
                    Fingerprint = fingerprint,
                    Origins = [diagnostic.Origins[0] with { Fingerprint = fingerprint }]
                };
            }
        }

        return diagnostic;
    }

    private static RoslynFindingContext ReadRoslynContext(JsonElement finding, JsonElement severity, string? snippet)
    {
        var crossReference = GetProperty(finding, "CrossReference");
        var loop = GetProperty(finding, "LoopExposure");
        var escalation = GetProperty(finding, "Escalation");
        return new RoslynFindingContext(
            RoslynSeverityName(severity), snippet, GetString(finding, "MethodName"),
            GetString(finding, "ServiceEndpoint"), GetString(finding, "ServiceEndpointSource"),
            GetStrings(finding, "ActionGroups"),
            crossReference.ValueKind == JsonValueKind.Object
                ? new RoslynCrossReference(GetString(crossReference, "Kind"), GetString(crossReference, "Method"),
                    GetString(crossReference, "Location"), GetString(crossReference, "Endpoint"),
                    GetPositiveInt(crossReference, "ExtraCount"))
                : null,
            loop.ValueKind == JsonValueKind.Object
                ? new RoslynLoopExposure(GetString(loop, "LoopMethod"), GetString(loop, "LoopLocation"),
                    GetItems(loop, "Path").Where(hop => hop.ValueKind == JsonValueKind.Object)
                        .Select(ReadRoslynCallSite).Where(site => site.Length > 0).ToArray())
                : null,
            escalation.ValueKind == JsonValueKind.Object
                ? new RoslynEscalation(RoslynSeverityName(GetProperty(escalation, "BaseSeverity")),
                    GetStrings(escalation, "Reasons"), GetPositiveInt(escalation, "NestedLoopDepth"))
                : null);
    }

    private static string ReadRoslynCallSite(JsonElement hop)
    {
        var file = GetString(hop, "CallerRelativePath");
        var location = !string.IsNullOrWhiteSpace(file) && GetPositiveInt(hop, "CallerLine") is int line
            ? $"{file}:{line}"
            : file;
        return string.Join(" · ", new[] { GetString(hop, "CallerMethodName"), location }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static JsonElement GetProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) ? property : default;

    private static IEnumerable<JsonElement> GetItems(JsonElement element, string name) =>
        GetProperty(element, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private static string[] GetStrings(JsonElement element, string name) =>
        GetItems(element, name).Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();

    private static string? RoslynSeverityName(JsonElement severity) => severity.ValueKind switch
    {
        JsonValueKind.String => severity.GetString(),
        JsonValueKind.Number when severity.TryGetInt32(out var value) => value switch
        {
            0 => "Medium",
            1 => "High",
            2 => "Critical",
            _ => null
        },
        _ => null
    };

    private static string? GetSnippetAnchor(string? snippet, string rule)
    {
        if (string.IsNullOrWhiteSpace(snippet))
        {
            return null;
        }

        var match = RoslynSnippetAnchor.Match(snippet.Trim());
        var anchor = match.Groups[rule == "DirectEntityInstantiation" ? "creation" : "call"];
        return anchor.Success ? anchor.Value : null;
    }

    public IReadOnlyList<Diagnostic> ReadAiReview(string json, string repositoryRoot)
    {
        using var document = JsonDocument.Parse(json);
        ReadOutputStatus(document.RootElement, "ai-code-review");
        if (!TryGetAiComments(document.RootElement, out var comments))
        {
            throw new FormatException("AI review JSON must contain a comments array.");
        }

        return ReadAiFindings(document.RootElement, comments, repositoryRoot);
    }

    public (IReadOnlyList<Diagnostic> Findings, string? CoverageWarning, AnalyzerCoverage? Coverage) ReadAiReviewCliOutput(string output, string repositoryRoot,
        bool requireVerifiedCoverage = false, bool actionableFindingsOnly = false)
    {
        var (findings, _, warning, coverage) = ReadAiOutput(output, repositoryRoot, requireVerifiedCoverage, actionableFindingsOnly);
        return (findings, warning, coverage);
    }

    internal (IReadOnlyList<Diagnostic> Findings, AnalyzerRunStatus Status, string? Message, AnalyzerCoverage? Coverage) ReadAiOutput(
        string output, string repositoryRoot, bool requireVerifiedCoverage, bool actionableFindingsOnly = false)
    {
        const string unverified = "The AI CLI did not confirm full coverage of the pull request. Previous AI findings remain open.";
        // ai-review 2.5.0 prints progress before and after the JSON report.
        // Parse a complete JSON value so braces and newlines in findings cannot delimit it.
        foreach (Match match in Regex.Matches(output, @"(?m)^\{").Reverse())
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output[match.Index..]));
            JsonDocument document;
            try
            {
                document = JsonDocument.ParseValue(ref reader);
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                var status = ReadOutputStatus(root, "ai-code-review");
                if (!TryGetAiComments(root, out var comments))
                {
                    if (status is not null)
                    {
                        throw new FormatException("The versioned AI review is missing its comments array.");
                    }
                    continue;
                }

                var findings = ReadAiFindings(root, comments, repositoryRoot, actionableFindingsOnly);
                var coverageReported = root.TryGetProperty("coverage", out var coverageValue);
                var coverage = coverageReported ? ReadCoverage(coverageValue) : null;
                if (status == AnalyzerRunStatus.Failed)
                {
                    var message = HasWarning(root, "bundle-execution-failed")
                        ? "The AI provider could not complete one or more review bundles. Findings from successful bundles are included."
                        : "The AI reviewer reported an execution failure.";
                    return (findings, AnalyzerRunStatus.Failed, message, coverage);
                }
                if (status is not null ? HasWarning(root, "truncated-diff") :
                    Regex.IsMatch(output[..match.Index], @"(?m)^⚠️ Diff truncated to \d+ lines per file\.\r?$"))
                {
                    return (findings, AnalyzerRunStatus.Partial, "The AI CLI truncated the diff.", coverage);
                }
                var completeness = root.TryGetProperty("complete", out var complete)
                    ? complete.ValueKind
                    : JsonValueKind.Undefined;
                var coverageUnknown = status == AnalyzerRunStatus.Partial || completeness == JsonValueKind.False ||
                    (requireVerifiedCoverage && status != AnalyzerRunStatus.Complete && completeness != JsonValueKind.True) ||
                    (coverageReported && coverage?.IsComplete != true);
                if (!coverageUnknown)
                {
                    return (findings, AnalyzerRunStatus.Complete, null, coverage);
                }

                var explanation = coverage is not null && coverage.ReviewedFiles == coverage.ReviewableFiles &&
                    coverage.ReviewableFiles < coverage.ChangedFiles
                        ? " All reviewable files were covered. Other changes had no reviewable additions or were outside the review scope."
                        : "";
                return (findings, AnalyzerRunStatus.Partial, unverified + explanation, coverage);
            }
        }

        // These successful early exits in 2.5.0 occur before the JSON formatter runs.
        if (Regex.IsMatch(output, @"(?m)^⚠️ (PR contains no code changes\.|After filtering additions only, the diff is empty\. No new code to review\.|No local code changes found to review\.|No eligible code changes found after filtering\.)\r?$"))
        {
            return requireVerifiedCoverage ? ([], AnalyzerRunStatus.Partial, unverified, null) :
                ([], AnalyzerRunStatus.Complete, null, null);
        }

        throw new FormatException("ai-review did not emit a structured JSON review. Use code-review-ai-cli 2.5.0.");
    }

    private static AnalyzerRunStatus? ReadOutputStatus(JsonElement root, string tool)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var version))
        {
            return null;
        }

        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
            GetString(root, "tool") != tool)
        {
            throw new FormatException($"Unsupported {tool} output. Expected schema version 1.");
        }

        var hasWarnings = false;
        if (root.TryGetProperty("warnings", out var warnings))
        {
            if (warnings.ValueKind != JsonValueKind.Array || warnings.EnumerateArray().Any(warning => warning.ValueKind != JsonValueKind.String))
            {
                throw new FormatException($"The {tool} output has invalid warning codes.");
            }
            hasWarnings = warnings.GetArrayLength() > 0;
        }

        return GetString(root, "status") switch
        {
            "complete" when !hasWarnings => AnalyzerRunStatus.Complete,
            "complete" => AnalyzerRunStatus.Partial,
            "partial" => AnalyzerRunStatus.Partial,
            "failed" => AnalyzerRunStatus.Failed,
            _ => throw new FormatException($"The {tool} output has an invalid execution status.")
        };
    }

    private static bool HasWarning(JsonElement root, string code) =>
        root.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array &&
        warnings.EnumerateArray().Any(warning => warning.ValueKind == JsonValueKind.String && warning.GetString() == code);

    private static QueryCreation? ReadQueryCreation(JsonElement finding) =>
        finding.TryGetProperty("QueryCreation", out var value) && value.ValueKind == JsonValueKind.Object &&
        GetPositiveInt(value, "Line") is { } line && line <= GetPositiveInt(finding, "LineNumber") &&
        GetString(value, "CodeAnchor") is { Length: > 0 } anchor ? new QueryCreation(line, anchor) : null;

    private static AnalyzerCoverage? ReadCoverage(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var submitted = CoverageCount("submittedFiles");
        if (!(CoverageCount("iteration") is > 0 and var iteration &&
               CoverageCount("changedFiles") is >= 0 and var changed &&
               CoverageCount("reviewableFiles") is >= 0 and var reviewable &&
               CoverageCount("reviewedFiles") is >= 0 and var reviewed && reviewed <= reviewable && reviewable <= changed &&
               (submitted is { } count ? count >= reviewed && count <= reviewable : !value.TryGetProperty("submittedFiles", out _))))
        {
            return null;
        }

        if (!value.TryGetProperty("reviewedPaths", out var paths) &&
            !value.TryGetProperty("excludedFiles", out _) && !value.TryGetProperty("filesWithoutAdditions", out _))
        {
            return new AnalyzerCoverage(iteration, changed, reviewable, reviewed, submitted);
        }

        if (paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() != reviewed ||
            CoverageCount("excludedFiles") is not (>= 0 and var excluded) ||
            CoverageCount("filesWithoutAdditions") is not (>= 0 and var withoutAdditions) ||
            (long)reviewable + excluded + withoutAdditions > changed)
        {
            return null;
        }

        var reviewedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths.EnumerateArray())
        {
            if (path.ValueKind != JsonValueKind.String || path.GetString() is not { Length: > 0 } name ||
                name.Contains('\\') || name.Split('/').Any(segment => segment is "" or "." or "..") || !reviewedPaths.Add(name))
            {
                return null;
            }
        }

        return new AnalyzerCoverage(iteration, changed, reviewable, reviewed, submitted, excluded, withoutAdditions)
        {
            ReviewedPaths = reviewedPaths
        };

        int? CoverageCount(string name) =>
            value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt32(out var count) ? count : null;
    }

    private static bool TryGetAiComments(JsonElement root, out JsonElement comments)
    {
        comments = default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (root.TryGetProperty("review", out var review))
        {
            root = review;
        }

        return root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("comments", out comments) &&
            comments.ValueKind == JsonValueKind.Array;
    }

    private static IReadOnlyList<Diagnostic> ReadAiFindings(
        JsonElement root, JsonElement comments, string repositoryRoot, bool actionableFindingsOnly = false)
    {
        var findings = ReadAiComments(comments, repositoryRoot);
        var redactions = ReadLocations(root, "redactions", repositoryRoot).ToArray();
        if (actionableFindingsOnly)
        {
            var redactedLines = redactions.Select(item => (item.Path, item.Line)).ToHashSet();
            findings.RemoveAll(finding => finding.RuleId is "ai-style" or "ai-praise" ||
                (finding.RuleId is "ai-security" or "ai-bug" &&
                 finding.Path is string path && finding.StartLine is int line &&
                 redactedLines.Contains((path, line)) &&
                 CredentialName.IsMatch(finding.Message) && CredentialLiteral.IsMatch(finding.Message)));

            foreach (var (location, path, line) in ReadLocations(root, "unpinnedDependencies", repositoryRoot))
            {
                var package = GetString(location, "package");
                if (package is not { Length: > 0 and <= 256 } || !PackageSpec.IsMatch(package))
                {
                    throw new FormatException("AI review JSON contains an invalid executable package specification.");
                }

                var separator = package.LastIndexOf('@');
                var name = separator > 0 ? package[..separator] : package;
                findings.RemoveAll(finding => finding.RuleId == "ai-security" &&
                    finding.Path == path && finding.StartLine == line &&
                    MentionsPackage(finding.Message, name) &&
                    FloatingDependency.IsMatch(finding.Message));
                findings.Add(CreateDiagnostic("cmf-dependency-check", "unpinned-executable-dependency",
                    $"The launcher can execute a different release of {package} without a repository change.",
                    DiagnosticLevel.Error, path, line, "Pin the executable package to an approved exact version."));
            }
        }

        foreach (var (_, path, line) in redactions)
        {
            findings.Add(CreateDiagnostic("cmf-secret-redaction", "secret-redacted",
                "A potential hard-coded credential was detected and redacted before AI review.",
                DiagnosticLevel.Error, path, line,
                "Remove the credential from source control and use a secret store. Rotate it if it was exposed."));
        }

        return findings;
    }

    private static bool MentionsPackage(string message, string package) =>
        Regex.IsMatch(message, $@"(?<![@\w./-]){Regex.Escape(package)}(?![\w./-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<(JsonElement Entry, string Path, int Line)> ReadLocations(
        JsonElement root, string property, string repositoryRoot)
    {
        if (!root.TryGetProperty(property, out var locations))
        {
            yield break;
        }

        if (locations.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException($"AI review JSON contains invalid {property} locations.");
        }

        foreach (var location in locations.EnumerateArray())
        {
            if (location.ValueKind != JsonValueKind.Object ||
                NormalizeAiPath(GetString(location, "file"), repositoryRoot) is not { Length: > 0 } path ||
                GetPositiveInt(location, "line") is not int line)
            {
                throw new FormatException($"AI review JSON contains an invalid {property} location.");
            }
            yield return (location, path, line);
        }
    }

    private static List<Diagnostic> ReadAiComments(JsonElement comments, string repositoryRoot)
    {
        var findings = new List<Diagnostic>();
        foreach (var comment in comments.EnumerateArray())
        {
            if (comment.ValueKind != JsonValueKind.Object ||
                GetString(comment, "comment") is not { } message ||
                string.IsNullOrWhiteSpace(message))
            {
                throw new FormatException("AI review JSON contains a comment without a message.");
            }

            var type = (GetString(comment, "type") ?? "review").Trim().ToLowerInvariant();
            findings.Add(CreateDiagnostic(
                tool: "ai-code-review",
                ruleId: $"ai-{type}",
                message: message,
                level: MapAiLevel(type),
                path: NormalizeAiPath(GetString(comment, "file"), repositoryRoot),
                line: GetPositiveInt(comment, "line"),
                suggestion: GetString(comment, "suggestion")) with
            {
                RoslynReference = GetString(comment, "roslynId") is { Length: 64 } id &&
                    GetString(comment, "roslynKind") is { Length: > 0 and <= 32 } kind
                        ? new RoslynReference(id, kind) : null
            });
        }

        return findings;
    }

    public IReadOnlyList<Diagnostic> Merge(params IEnumerable<Diagnostic>[] sources)
    {
        var unique = sources.SelectMany(source => source)
            .DistinctBy(diagnostic => (diagnostic.Tool, diagnostic.Fingerprint))
            .ToArray();

        return FindingEquivalence.Merge(unique)
            .OrderBy(diagnostic => diagnostic.Path, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.StartLine)
            .ThenBy(diagnostic => diagnostic.StartColumn)
            .ThenBy(diagnostic => diagnostic.RuleId, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Fingerprint, StringComparer.Ordinal)
            .ToArray();
    }

    private static Diagnostic CreateDiagnostic(
        string tool, string ruleId, string message, DiagnosticLevel level, string? path,
        int? line, string? suggestion, int? column = null, string? codeAnchor = null)
    {
        var fingerprintInput = JsonSerializer.Serialize(new { tool, ruleId, path, line, column, codeAnchor, message, suggestion, level });
        var fingerprint = HashFingerprint(fingerprintInput);
        return new Diagnostic(tool, ruleId, message, level, path, line, column, suggestion, fingerprint, codeAnchor);
    }

    private static string HashFingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static DiagnosticLevel MapRoslynLevel(JsonElement severity) => severity.ValueKind switch
    {
        JsonValueKind.String => MapRoslynLevelName(severity.GetString()),
        JsonValueKind.Null => DiagnosticLevel.Warning,
        JsonValueKind.Number when severity.TryGetInt32(out _) => MapRoslynLevelName(RoslynSeverityName(severity)
            ?? throw new FormatException("The scanner returned an unknown numeric severity.")),
        _ => throw new FormatException("The scanner returned an invalid severity.")
    };

    private static DiagnosticLevel MapRoslynLevelName(string? severity) => severity?.ToLowerInvariant() switch
    {
        "critical" or "high" => DiagnosticLevel.Error,
        "low" => DiagnosticLevel.Note,
        _ => DiagnosticLevel.Warning
    };

    private static DiagnosticLevel MapAiLevel(string? type) => type?.ToLowerInvariant() switch
    {
        "bug" or "security" => DiagnosticLevel.Error,
        "praise" => DiagnosticLevel.Note,
        _ => DiagnosticLevel.Warning
    };

    private static string? NormalizeAiPath(string? path, string repositoryRoot)
    {
        if (path?.StartsWith('/') == true &&
            !path.StartsWith(repositoryRoot.Replace('\\', '/').TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            path = path.TrimStart('/');
        }

        return NormalizePath(path, repositoryRoot);
    }

    private static string? NormalizePath(string? path, string repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalizedPath = path.Replace('\\', '/');
        var normalizedRoot = repositoryRoot.Replace('\\', '/').TrimEnd('/');
        if (normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (normalizedPath.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = normalizedPath[(normalizedRoot.Length + 1)..];
        }
        else if (Path.IsPathRooted(normalizedPath))
        {
            normalizedPath = Path.GetRelativePath(repositoryRoot, normalizedPath).Replace('\\', '/');
        }

        return normalizedPath.TrimStart('/');
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int? GetPositiveInt(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value)
            ? value > 0 ? value : null
            : null;
}
