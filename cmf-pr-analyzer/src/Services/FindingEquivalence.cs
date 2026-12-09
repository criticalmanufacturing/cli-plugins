using System.Text.RegularExpressions;
using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

internal static class FindingEquivalence
{
    // Match a complete claim about one quoted C# expression. Broad categories such
    // as ai-performance and free-text keyword matches are insufficient evidence.
    private static readonly Regex LoopClaim = new(
        @"\A(?:\[P[0-4]\]\s+)?(?:(?:calling|invoking|executing|running) )?`(?<anchor>[^`\r\n]+)`\s+(?:(?:is called|is executed|runs)\s+)?(?:inside|within|in)\s+(?:a|the|this)\s+(?:(?:for|foreach|while)\s+)?loop\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The primary claim identifies a single per-item orchestration call. The rest
    // of the finding can explain the cost and consequences of that call.
    private static readonly Regex OrchestrationLoopClaim = new(
        @"\A(?:\[P[0-4]\]\s+)?(?:(?:calling|invoking|executing|running) )?`(?<anchor>[^`\r\n]+)`\s+(?:(?:inside|within|in)\s+(?:a|the|this)\s+(?:(?:for|foreach|while)\s+)?loop\s+)?(?:makes|performs|issues|executes)\s+(?:one|an?|a separate)\s+orchestration call\s+(?:per|for each)\s+(?:item|iteration)(?:\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex FactoryClaim = new(
        @"\A(?:\[P[0-4]\]\s+)?(?:directly (?:constructing|instantiating) )`(?<anchor>[^`\r\n]+)`\s+bypasses\s+(?:the|an)\s+entity factory\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ForeignKeyClaim = new(
        @"\A(?:\[P[0-4]\]\s+)?`(?<anchor>[^`\r\n]+)`\s+(?:lazily loads|loads|dereferences)\b[^.\r\n]*?\b(?:only|just) to read\b[^.\r\n]*?\b(?:foreign[ -]key(?: id)?|definition id|id)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex LoadDepthClaim = new(
        @"\A(?:\[P[0-4]\]\s+)?`(?<anchor>[^`\r\n]+)`\s+(?:uses a load depth greater than one\.?\z|loads\s+(?<depth>\d+|two|three|four|five|six|seven|eight|nine|ten|multiple)\s+(?:relation levels|levels of relations)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex LowerLoadDepth = new(
        @"\A(?:(?:load with|(?:set|reduce)\s+)(?:\s*`?levelsToLoad`?)(?:\s+to)?\s+`?1`?\b|(?:use|prefer)\s+(?:the\s+)?(?:default\s+)?(?:single|one)[ -]level load\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly string[] DepthWords = ["two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];

    private static readonly Regex RepeatedQueryClaim = new(
        @"\bquery(?: object)? (?:is )?(?:built|created|constructed) and executed (?:for |on |in )?(?:each|every|once per)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex QuotedOperation = new(@"(?<!`)\x60([^`\r\n]+)\x60(?!`)", RegexOptions.CultureInvariant);

    public static IEnumerable<Diagnostic> Merge(IReadOnlyCollection<Diagnostic> diagnostics)
    {
        var occurrences = diagnostics.SelectMany(diagnostic => GetRoslynKeys(diagnostic)
            .Select(key => (Key: key, Diagnostic: diagnostic))).ToArray();
        var roslyn = occurrences.ToLookup(item => item.Key, item => item.Diagnostic);
        var byId = occurrences.ToLookup(item => item.Diagnostic.Fingerprint, StringComparer.Ordinal);
        var matches = diagnostics.SelectMany(diagnostic => (diagnostic.RoslynReference is { } reference
                ? MatchReference(diagnostic, reference, byId[reference.Id], roslyn)
                : GetAiKeys(diagnostic).SelectMany(key => roslyn[key]))
                .Distinct().Select(candidate => (Ai: diagnostic, Roslyn: candidate)))
            .ToArray();
        var matchesByAi = matches.ToLookup(pair => pair.Ai, pair => pair.Roslyn);
        var matchesByRoslyn = matches.ToLookup(pair => pair.Roslyn, pair => pair.Ai);

        var replacements = new Dictionary<Diagnostic, Diagnostic>();
        var mergedAi = new HashSet<Diagnostic>();
        foreach (var group in matchesByRoslyn)
        {
            // Multiple occurrences or multiple possible counterparts are ambiguous.
            if (group.Count() != 1 || matchesByAi[group.Single()].Count() != 1)
            {
                continue;
            }

            var primary = group.Key;
            var secondary = group.Single();
            replacements.Add(primary, primary with
            {
                Level = primary.Level <= secondary.Level ? primary.Level : secondary.Level,
                Origins = [.. primary.Origins, .. secondary.Origins]
            });
            mergedAi.Add(secondary);
        }

        return diagnostics.Where(diagnostic => !mergedAi.Contains(diagnostic))
            .Select(diagnostic => replacements.GetValueOrDefault(diagnostic, diagnostic));
    }

    internal static string? ReferenceKind(Diagnostic diagnostic) =>
        GetRoslynKeys(diagnostic).Any() ? GetReferenceKind(diagnostic.RuleId) : null;

    private static string? GetReferenceKind(string rule) => rule switch
    {
        "LoadInsideLoop" => "load-in-loop",
        "SaveInsideLoop" => "save-in-loop",
        "ResolveInsideLoop" => "resolve-in-loop",
        "QueryExecuteInsideLoop" => "query-execution-in-loop",
        "OrchestrationSingularInsideLoop" or "OrchestrationNoBulkInsideLoop" => "orchestration-in-loop",
        "DirectEntityInstantiation" => "entity-factory",
        "LoadReferenceForFkOnly" => "foreign-key-load",
        "LevelsToLoadGreaterThanOne" => "load-depth",
        _ => null
    };

    private static IEnumerable<Diagnostic> MatchReference(Diagnostic ai, RoslynReference reference,
        IEnumerable<(Occurrence Key, Diagnostic Diagnostic)> candidates, ILookup<Occurrence, Diagnostic> roslyn)
    {
        if (ai.Tool != "ai-code-review" || !HasLocation(ai) ||
            !(reference.Kind == "entity-factory" ? ai.RuleId is "ai-bug" or "ai-suggestion" : ai.RuleId == "ai-performance"))
        {
            yield break;
        }

        // A loop finding and a load depth finding can quote the exact same invocation.
        if ((reference.Kind == "load-depth" && ReadLoadDepthClaim(ai) is null) ||
            (reference.Kind == "load-in-loop" && LoadDepthClaim.IsMatch(ai.Message.Trim())))
        {
            yield break;
        }

        var expressions = QuotedOperation.Matches(ai.Message);
        if (expressions.Count != 1 || CSharpFindingEvidence.ExpressionKey(expressions[0].Groups[1].Value) is not { } expression)
        {
            yield break;
        }

        foreach (var (key, diagnostic) in candidates)
        {
            if (GetReferenceKind(diagnostic.RuleId) == reference.Kind &&
                key.Path == ai.Path && key.Line == ai.StartLine && key.Anchor == expression &&
                roslyn[key].Distinct().Take(2).Count() == 1)
            {
                yield return diagnostic;
            }
        }
    }

    private static IEnumerable<Occurrence> GetRoslynKeys(Diagnostic diagnostic)
    {
        if (diagnostic.Tool != "cmf-codereview" || !HasLocation(diagnostic))
        {
            yield break;
        }

        var expression = diagnostic.QueryExecutionAnchor ?? diagnostic.CodeAnchor;
        if (string.IsNullOrWhiteSpace(expression) || CSharpFindingEvidence.ExpressionKey(expression) is not { } anchor)
        {
            yield break;
        }

        var issue = diagnostic.RuleId switch
        {
            "LoadInsideLoop" or "SaveInsideLoop" or "ResolveInsideLoop" or "QueryExecuteInsideLoop"
                => Issue.Loop,
            "OrchestrationSingularInsideLoop" or "OrchestrationNoBulkInsideLoop" => Issue.OrchestrationLoop,
            "DirectEntityInstantiation" => Issue.Factory,
            "LoadReferenceForFkOnly" => Issue.ForeignKeyLoad,
            "LevelsToLoadGreaterThanOne" when CSharpFindingEvidence.ReadLoadDepth(expression) > 1 => Issue.LoadDepth,
            _ => (Issue?)null
        };
        if (issue is { } kind)
        {
            yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine!.Value, anchor, kind);
        }
        if (diagnostic.RuleId == "QueryExecuteInsideLoop" && diagnostic.QueryCreation is { } creation &&
            CSharpFindingEvidence.ExpressionKey(creation.CodeAnchor) is { } creationAnchor)
        {
            yield return new Occurrence(diagnostic.Path!, creation.Line, creationAnchor, Issue.QueryCreation);
            // The reviewer may quote the execution while anchoring the report to
            // the changed declaration. The same verified relationship covers both.
            yield return new Occurrence(diagnostic.Path!, creation.Line, anchor, Issue.Loop);
        }
    }

    private static IEnumerable<Occurrence> GetAiKeys(Diagnostic diagnostic)
    {
        if (diagnostic.Tool != "ai-code-review" || !HasLocation(diagnostic) ||
            diagnostic.RuleId is not ("ai-performance" or "ai-bug" or "ai-suggestion"))
        {
            yield break;
        }

        var message = diagnostic.Message.Trim();
        var loop = LoopClaim.Match(message);
        if (diagnostic.RuleId == "ai-performance" && loop.Success &&
            CSharpFindingEvidence.ExpressionKey(ReadAiAnchor(loop)) is { } anchor)
        {
            yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine!.Value, anchor, Issue.Loop);
            yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine.Value, anchor, Issue.OrchestrationLoop);
            if (diagnostic.Suggestion is { } suggestion && RepeatedQueryClaim.IsMatch(suggestion))
            {
                yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine.Value, anchor, Issue.QueryCreation);
            }
            yield break;
        }

        if (diagnostic.RuleId == "ai-performance" && OrchestrationLoopClaim.Match(message) is { Success: true } orchestration &&
            CSharpFindingEvidence.ExpressionKey(ReadAiAnchor(orchestration)) is { } orchestrationAnchor)
        {
            yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine!.Value, orchestrationAnchor, Issue.OrchestrationLoop);
            yield break;
        }

        var factory = FactoryClaim.Match(message);
        if (diagnostic.RuleId is ("ai-bug" or "ai-suggestion") && factory.Success &&
            CSharpFindingEvidence.ExpressionKey(ReadAiAnchor(factory)) is { } factoryAnchor)
        {
            yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine!.Value, factoryAnchor, Issue.Factory);
        }
        if (diagnostic.RuleId == "ai-performance" && ForeignKeyClaim.Match(message) is { Success: true } foreignKey &&
            CSharpFindingEvidence.ExpressionKey(ReadAiAnchor(foreignKey)) is { } foreignKeyAnchor)
        {
            yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine!.Value, foreignKeyAnchor, Issue.ForeignKeyLoad);
        }
        if (diagnostic.RuleId == "ai-performance" && ReadLoadDepthClaim(diagnostic) is { } depthAnchor)
        {
            yield return new Occurrence(diagnostic.Path!, diagnostic.StartLine!.Value, depthAnchor, Issue.LoadDepth);
        }
    }

    private static string? ReadLoadDepthClaim(Diagnostic diagnostic)
    {
        var claim = LoadDepthClaim.Match(diagnostic.Message.Trim());
        if (!claim.Success || CSharpFindingEvidence.ReadLoadDepth(ReadAiAnchor(claim)) is not (> 1 and var actualDepth))
        {
            return null;
        }

        var reportedDepth = claim.Groups["depth"].Value;
        if (reportedDepth.Length > 0)
        {
            // A depth observation can also appear in a loop finding. Check the proposed correction.
            if (diagnostic.Suggestion is not { } suggestion || !LowerLoadDepth.IsMatch(suggestion.Trim()))
            {
                return null;
            }

            var matches = int.TryParse(reportedDepth, out var number)
                ? actualDepth == number
                : reportedDepth.Equals("multiple", StringComparison.OrdinalIgnoreCase) ||
                    Array.FindIndex(DepthWords, word => word.Equals(reportedDepth, StringComparison.OrdinalIgnoreCase)) + 2 == actualDepth;
            if (!matches)
            {
                return null;
            }
        }

        return CSharpFindingEvidence.ExpressionKey(ReadAiAnchor(claim));
    }

    internal static bool IsSameOccurrence(Diagnostic roslyn, Diagnostic ai) =>
        GetRoslynKeys(roslyn).Intersect(GetAiKeys(ai)).Any();

    private static string ReadAiAnchor(Match claim)
    {
        var anchor = claim.Groups["anchor"].Value.Trim();
        return anchor.EndsWith(';') ? anchor[..^1].TrimEnd() : anchor;
    }

    private static bool HasLocation(Diagnostic diagnostic) =>
        !string.IsNullOrWhiteSpace(diagnostic.Path) && diagnostic.StartLine is > 0;

    private enum Issue
    {
        Loop,
        OrchestrationLoop,
        Factory,
        QueryCreation,
        ForeignKeyLoad,
        LoadDepth
    }

    private readonly record struct Occurrence(string Path, int Line, string Anchor, Issue Issue);
}
