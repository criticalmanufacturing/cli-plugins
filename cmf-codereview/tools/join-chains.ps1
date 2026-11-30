<#
.SYNOPSIS
    Joins same-class/cross-class candidates to terminal candidates. Results require validation.
.DESCRIPTION
    Run from a scratch directory. InputPath and OutputPath select the JSON reports.
#>
param([string]$InputPath = "./candidates.json", [string]$OutputPath = "./joined-chains.json")
$ErrorActionPreference = "Stop"
$candidates = @(Get-Content -LiteralPath $InputPath -Raw | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $null -ne $_ })
$sameOrCross = $candidates | Where-Object { $_.Kind -in @("same-class","cross-class") }
$boWraps = $candidates | Where-Object { $_.Kind -eq "bo-wrap" }
$boWrapsByOuter = $boWraps | Group-Object Outer -AsHashTable -AsString

$chains = @()
foreach ($edge in $sameOrCross) {
    $targetMethod = ($edge.Target -split '\.')[-1]
    if ($boWrapsByOuter.ContainsKey($targetMethod)) {
        foreach ($wrap in $boWrapsByOuter[$targetMethod]) {
            $chains += [PSCustomObject]@{
                Outer = $edge.Outer
                OuterFile = $edge.File
                OuterLine = $edge.Line
                Kind = $edge.Kind
                Mid = $edge.Target
                MidFile = $wrap.File
                MidLine = $wrap.Line
                TerminalBO = $wrap.Target
            }
        }
    }
}
Write-Host "Same/cross-class candidates: $($sameOrCross.Count)"
Write-Host "Joined 2-hop chains (outer -> mid -> BO wrap): $($chains.Count)"
ConvertTo-Json -InputObject @($chains) -Depth 4 | Set-Content -LiteralPath $OutputPath -Encoding utf8
$chains | Select-Object Outer, Mid, TerminalBO, OuterFile -Unique | Format-Table -AutoSize | Out-String -Width 300
