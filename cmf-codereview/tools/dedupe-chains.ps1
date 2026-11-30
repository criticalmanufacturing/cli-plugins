<#
.SYNOPSIS
    Deduplicates joined candidates by outer/intermediate pair. Results require validation.
.DESCRIPTION
    Run from a scratch directory. InputPath and OutputPath select the JSON reports.
#>
param([string]$InputPath = "./joined-chains.json", [string]$OutputPath = "./unique-pairs.json")
$ErrorActionPreference = "Stop"
$chains = @(Get-Content -LiteralPath $InputPath -Raw | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $null -ne $_ })
$unique = @($chains | Select-Object Outer, Mid, OuterFile, OuterLine -Unique | Sort-Object OuterFile, Outer)
Write-Host "Unique (Outer -> Mid) structural pairs: $($unique.Count)"
ConvertTo-Json -InputObject @($unique) -Depth 4 | Set-Content -LiteralPath $OutputPath -Encoding utf8
$unique | Format-Table -AutoSize | Out-String -Width 300
