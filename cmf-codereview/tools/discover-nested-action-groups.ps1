<#
.SYNOPSIS
    Finds candidate nested Action Group edges in a supplied source directory.
.DESCRIPTION
    Uses regexes to identify same-class calls, orchestration-shaped field calls and output-shaped
    member calls. Results are candidates requiring independent validation; type identity, overloads,
    unusual formatting and nested business-object calls are not resolved. The catalog is never
    modified automatically. Keep generated reports outside the analyzed repository.
.PARAMETER RepoRoot
    Root of the source repository to inspect.
.PARAMETER OrchestrationSubPath
    Relative directory to scan. Defaults to Orchestration.
.PARAMETER OutputPath
    JSON candidate report path. Defaults to ./candidates.json.
.EXAMPLE
    ./discover-nested-action-groups.ps1 -RepoRoot <repository-root> -OrchestrationSubPath Orchestration
#>

param(
    [Parameter(Mandatory = $true)]
    [string]$RepoRoot,

    [string]$OrchestrationSubPath = "Orchestration",

    [string]$OutputPath = "./candidates.json"
)

$ErrorActionPreference = "Stop"

# Exclude common LINQ and collection calls from candidate matching.
$LinqBlacklist = @(
    "Where", "Select", "SelectMany", "Any", "All", "Count", "First", "FirstOrDefault", "Last",
    "LastOrDefault", "Single", "SingleOrDefault", "ElementAt", "ElementAtOrDefault", "ToDictionary",
    "ToList", "ToArray", "ToHashSet", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
    "GroupBy", "Sum", "Max", "Min", "Average", "Contains", "Distinct", "Skip", "Take", "Cast", "OfType",
    "Aggregate", "Concat", "Union", "Intersect", "Except", "Reverse", "Zip", "Chunk"
)

$orchestrationRoot = Join-Path $RepoRoot $OrchestrationSubPath
if (-not (Test-Path $orchestrationRoot)) {
    throw "Orchestration root not found: $orchestrationRoot"
}

$publicMethodDeclRegex = [regex]'^\s*public\s+(?:virtual\s+|override\s+|async\s+|sealed\s+)*[\w<>\[\],\.\?\s]+?\s+(\w+)\s*\('
$orchestrationFieldRegex = [regex]'(?:private|protected)(?:\s+readonly)?\s+(I?\w*[Oo]rchestration\w*)\s+(_\w+)\s*;'
$sameClassCallRegex = [regex]'(?<!\.)\b(\w+)\s*\('
$crossClassCallRegex = [regex]'\b(_\w*[Oo]rchestration\w*)\.(\w+)\s*\('
$boWrapCallRegex = [regex]'\b(\w*[Oo]utput|\w*[Rr]esult)\.(\w+)\.(\w+)\s*\('

$candidates = @()
$files = Get-ChildItem -Path $orchestrationRoot -Recurse -Filter "*.cs" -File |
    Where-Object { $_.FullName -notmatch '[\\/](obj|bin)[\\/]' } | Sort-Object FullName

Write-Host "Scanning $($files.Count) files under $orchestrationRoot ..."

foreach ($file in $files) {
    $lines = @(Get-Content -LiteralPath $file.FullName)
    if (-not $lines) { continue }

    # Pass 1: every public method declaration in this file -- (name, startLine), used both as the
    # same-class call target set and as method-range boundaries for pass 2.
    $methodStarts = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $match = $publicMethodDeclRegex.Match($lines[$i])
        if ($match.Success) {
            $methodStarts += [PSCustomObject]@{ Name = $match.Groups[1].Value; Line = $i }
        }
    }
    if ($methodStarts.Count -eq 0) { continue }

    $methodNames = [System.Collections.Generic.HashSet[string]]::new([string[]]($methodStarts | ForEach-Object { $_.Name }))

    # Orchestration-typed fields declared anywhere in the file -- used for the cross-class heuristic.
    $orchestrationFields = @{}
    foreach ($line in $lines) {
        $fieldMatch = $orchestrationFieldRegex.Match($line)
        if ($fieldMatch.Success) {
            $orchestrationFields[$fieldMatch.Groups[2].Value] = $fieldMatch.Groups[1].Value
        }
    }

    # Pass 2: scan each method's approximate body (its start line to the line before the next method
    # declaration, or EOF) for the three call shapes.
    for ($m = 0; $m -lt $methodStarts.Count; $m++) {
        $outerName = $methodStarts[$m].Name
        $bodyStart = $methodStarts[$m].Line
        $bodyEnd = if ($m + 1 -lt $methodStarts.Count) { $methodStarts[$m + 1].Line - 1 } else { $lines.Count - 1 }

        for ($ln = $bodyStart; $ln -le $bodyEnd; $ln++) {
            $text = $lines[$ln]
            $lineNumber = $ln + 1

            foreach ($sameClassMatch in $sameClassCallRegex.Matches($text)) {
                $target = $sameClassMatch.Groups[1].Value
                if ($target -ne $outerName -and $methodNames.Contains($target)) {
                    $candidates += [PSCustomObject]@{
                        File = $file.FullName.Substring($RepoRoot.Length).TrimStart('\', '/')
                        Line = $lineNumber
                        Outer = $outerName
                        Kind = "same-class"
                        Target = $target
                        Evidence = $text.Trim()
                    }
                }
            }

            foreach ($crossClassMatch in $crossClassCallRegex.Matches($text)) {
                $fieldName = $crossClassMatch.Groups[1].Value
                $method = $crossClassMatch.Groups[2].Value
                $typeName = if ($orchestrationFields.ContainsKey($fieldName)) { $orchestrationFields[$fieldName] } else { $fieldName }
                $candidates += [PSCustomObject]@{
                    File = $file.FullName.Substring($RepoRoot.Length).TrimStart('\', '/')
                    Line = $lineNumber
                    Outer = $outerName
                    Kind = "cross-class"
                    Target = "$typeName.$method"
                    Evidence = $text.Trim()
                }
            }

            foreach ($boWrapMatch in $boWrapCallRegex.Matches($text)) {
                $verb = $boWrapMatch.Groups[3].Value
                if ($LinqBlacklist -notcontains $verb) {
                    $entity = $boWrapMatch.Groups[2].Value
                    $candidates += [PSCustomObject]@{
                        File = $file.FullName.Substring($RepoRoot.Length).TrimStart('\', '/')
                        Line = $lineNumber
                        Outer = $outerName
                        Kind = "bo-wrap"
                        Target = "$entity.$verb"
                        Evidence = $text.Trim()
                    }
                }
            }
        }
    }
}

ConvertTo-Json -InputObject @($candidates) -Depth 4 | Set-Content -Path $OutputPath -Encoding utf8
Write-Host "Wrote $($candidates.Count) candidates to $OutputPath"
Write-Host ""
Write-Host "By kind:"
$candidates | Group-Object Kind | Sort-Object Count -Descending | ForEach-Object { Write-Host "  $($_.Name): $($_.Count)" }
Write-Host ""
Write-Host "Next step: review $OutputPath (grouped/filtered as needed), open each candidate's File/Line to"
Write-Host "confirm it's real, then add confirmed edges to src/Data/nested-action-groups.json."

return $candidates
