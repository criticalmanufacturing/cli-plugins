<#
.SYNOPSIS
Plans and applies a manual Azure DevOps to GitHub issue sync for one release.

.DESCRIPTION
Reads the selected Azure DevOps Epic and previews GitHub issues, milestones, labels,
Project membership and sub-issue links. Type APPLY at the final prompt to write to
GitHub, or press Enter to exit. Azure DevOps is read-only. See the README in this
directory for setup, credentials and examples. An encryptedGitHubToken in the private
release JSON can authenticate a private Project preview or an approved apply.

.PARAMETER ConfigFile
Path to the private JSON containing the ADO source, GitHub destination, credentials
and releases. Store it under .private or outside the repository.

.PARAMETER Version
Selects the release in the JSON. Can be omitted when the file contains only one release.

.PARAMETER RefreshAdoPat
Prompts for a replacement Azure DevOps PAT. An interactive run saves it encrypted
after a successful preview.

.PARAMETER PreviewFile
Exports an HTML report and exits without asking to apply changes. A relative filename
is saved next to the configuration file. Use .private or a directory outside the repository.

.PARAMETER Help
Shows command help and exits without loading credentials or contacting either service.

.EXAMPLE
pwsh -File .\Sync-AdoIssues.ps1 -Help

.EXAMPLE
pwsh -File .\Sync-AdoIssues.ps1 -ConfigFile .\.private\codereview.json -Version 1.4.0

.EXAMPLE
pwsh -File .\Sync-AdoIssues.ps1 -ConfigFile .\.private\audit.json -PreviewFile 0.2.0-preview.html
#>

#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$ConfigFile,
    [string]$Version,
    [switch]$RefreshAdoPat,
    [string]$PreviewFile,
    [switch]$Help
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if ($Help) {
    Get-Help -Name $PSCommandPath -Detailed
    return
}

function Read-Secret {
    param([string]$Prompt)
    $secret = Read-Host $Prompt -AsSecureString
    if (!$secret.Length) {
        $secret.Dispose()
        throw 'The token cannot be blank.'
    }
    return $secret
}

function Get-AdoToken {
    param([System.Collections.IDictionary]$Config, [switch]$Refresh)

    if ($env:ADO_WORK_ITEMS_PAT -and !$Refresh) { return $env:ADO_WORK_ITEMS_PAT }
    $secret = $null
    if ($Config['encryptedAdoPat'] -and !$Refresh) {
        try {
            $secret = ConvertTo-SecureString -String $Config['encryptedAdoPat']
        } catch {
            Write-Warning 'Windows could not decrypt the saved Azure DevOps PAT. Enter a replacement.'
        }
    }

    $savePat = $null -eq $secret
    if ($savePat) { $secret = Read-Secret 'Azure DevOps PAT with Work Items (Read)' }
    try {
        # Without an explicit key, these cmdlets protect the saved PAT with Windows DPAPI.
        if ($savePat) { $Config['encryptedAdoPat'] = ConvertFrom-SecureString -SecureString $secret }
        return ConvertFrom-SecureString -SecureString $secret -AsPlainText
    } finally {
        $secret.Dispose()
    }
}

function Get-GitHubToken {
    param([System.Collections.IDictionary]$Config, [string]$Prompt)
    if ($env:GH_TOKEN) { return $env:GH_TOKEN }
    $secret = $null
    if ($Config['encryptedGitHubToken']) {
        try {
            $secret = ConvertTo-SecureString -String $Config['encryptedGitHubToken']
        } catch {
            Write-Warning 'Windows could not decrypt the saved GitHub token. Enter a token for this run.'
        }
    }
    if ($null -eq $secret) { $secret = Read-Secret $Prompt }
    try {
        return ConvertFrom-SecureString -SecureString $secret -AsPlainText
    } finally {
        $secret.Dispose()
    }
}

function Show-Preview {
    param([string]$Path)
    $arguments = @('preview', $Path, '--json') + $versionArguments
    if ($PreviewFile) { $arguments += @('--report', $PreviewFile) }
    $output = & $node $engine @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Preview failed.' }

    $plan = $output | ConvertFrom-Json
    foreach ($line in $plan.lines) { Write-Host $line }
    return $plan
}

if (!$IsWindows) { throw 'This script requires Windows to encrypt the saved Azure DevOps PAT.' }
if (!$ConfigFile) { throw 'Pass -ConfigFile with the path to your private release JSON, or use -Help.' }

$node = (Get-Command node -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$engine = Join-Path $PSScriptRoot 'sync-ado-issues.mjs'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$ignoredRoot = Join-Path $PSScriptRoot '.private'
$configPath = [IO.Path]::GetFullPath($ConfigFile)
if ([IO.Path]::GetExtension($configPath) -ne '.json' -or !(Test-Path -LiteralPath $configPath -PathType Leaf)) {
    throw 'Choose an existing private .json configuration file.'
}
$privateRoot = Split-Path -Parent $configPath
$comparison = [StringComparison]::OrdinalIgnoreCase
$inRepo = $privateRoot.Equals($repoRoot, $comparison) -or
    $privateRoot.StartsWith($repoRoot + [IO.Path]::DirectorySeparatorChar, $comparison)
$isIgnored = $privateRoot.Equals($ignoredRoot, $comparison) -or
    $privateRoot.StartsWith($ignoredRoot + [IO.Path]::DirectorySeparatorChar, $comparison)
if ($inRepo -and !$isIgnored) {
    throw 'Choose the Git-ignored .private directory or a directory outside the repository.'
}
if ($PreviewFile -and ![IO.Path]::IsPathFullyQualified($PreviewFile)) {
    $PreviewFile = [IO.Path]::GetFullPath($PreviewFile, $privateRoot)
}

$document = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json -AsHashtable
if ($document -isnot [System.Collections.IDictionary]) { throw 'The private JSON must contain a configuration object.' }
$config = $document
$releaseSettings = $document
$versionArguments = @()
if ($document.Contains('releases')) {
    $releases = $document['releases']
    if ($releases -isnot [System.Collections.IDictionary] -or !$releases.Count) {
        throw 'Set releases to a non-empty object keyed by version.'
    }
    if (!$Version -and $releases.Count -eq 1) { $Version = @($releases.Keys)[0] }
    if (!$Version -or !$releases.Contains($Version)) {
        throw "Select a release with -Version. Available versions: $($releases.Keys -join ', ')."
    }
    $releaseSettings = $releases[$Version]
    if ($releaseSettings -isnot [System.Collections.IDictionary]) {
        throw 'The selected release must contain a configuration object.'
    }
    $config = @{} + $document
    foreach ($key in $releaseSettings.Keys) {
        $config[$key] = $releaseSettings[$key]
    }
}
if ($Version) {
    if (!$document.Contains('releases') -and $Version -cne $document['version']) {
        throw 'The requested version does not match the release in the configuration.'
    }
    $versionArguments = @('--version', $Version)
}
if ($config['github'] -isnot [System.Collections.IDictionary] -or
    !($config['githubMilestoneTitle'] ?? $config['github']['milestoneTitle'])) {
    throw 'Set the destination milestone title in github.milestoneTitle or githubMilestoneTitle.'
}
if ($config['identityKey'] -notmatch '^[0-9a-f]{64}$') {
    throw 'Set identityKey to a 64-digit hexadecimal key. Reuse the original key for releases sharing a GitHub repository.'
}

# Validate changes with a preview before replacing the saved configuration.
$stagedPath = Join-Path $privateRoot ([guid]::NewGuid().ToString() + '.json')
$previousAdoToken = $env:ADO_WORK_ITEMS_PAT
$previousGitHubToken = $env:GH_TOKEN
try {
    $savedAdoPat = $config['encryptedAdoPat']
    $env:ADO_WORK_ITEMS_PAT = Get-AdoToken -Config $config -Refresh:$RefreshAdoPat
    if ($config['encryptedAdoPat'] -cne $savedAdoPat) {
        # Replace the PAT where it is defined so a shared root PAT stays shared across releases.
        $patOwner = if ($releaseSettings.Contains('encryptedAdoPat')) { $releaseSettings } else { $document }
        $patOwner['encryptedAdoPat'] = $config['encryptedAdoPat']
    }
    if ($config['github'] -is [System.Collections.IDictionary] -and
        $config['github']['authenticatedPreview'] -eq $true) {
        $env:GH_TOKEN = Get-GitHubToken -Config $config -Prompt 'GitHub token with read access to Issues and the target Project'
    }

    $document | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $stagedPath -Encoding utf8NoBOM
    $plan = Show-Preview $stagedPath
    if ($PreviewFile) {
        Write-Host "Private preview saved to $([IO.Path]::GetFullPath($PreviewFile)). No GitHub issues were changed."
        return
    }
    Move-Item -LiteralPath $stagedPath -Destination $configPath -Force

    if ($plan.unresolved.Count -gt 0) {
        Write-Host ''
        Write-Host 'Verify each match in Azure DevOps before answering. Press Enter to leave the issue unresolved.'
        $updated = $false
        foreach ($issueNumber in $plan.unresolved) {
            do {
                $answer = (Read-Host "GitHub #$issueNumber - enter the ADO ID, GITHUB for GitHub-only, or press Enter to skip").Trim()
                $id = 0
                $isId = [int]::TryParse($answer, [ref]$id) -and $id -gt 0
                $valid = !$answer -or $answer -ieq 'GITHUB' -or
                    ($isId -and !$config.existingIssues.Contains([string]$id))
                if (!$valid) { Write-Host 'Enter a valid ADO ID that has not already been mapped.' }
            } until ($valid)
            if (!$answer) { continue }
            if ($isId) {
                $config.existingIssues[[string]$id] = $issueNumber
            } else {
                $config.githubOnlyIssues += $issueNumber
            }
            $updated = $true
        }
        if ($updated) {
            $releaseSettings['githubOnlyIssues'] = $config.githubOnlyIssues
            $document | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $stagedPath -Encoding utf8NoBOM
            $plan = Show-Preview $stagedPath
            Move-Item -LiteralPath $stagedPath -Destination $configPath -Force
        }
    }

    if ($plan.unresolved.Count -gt 0) {
        Write-Host 'Some issues remain unresolved. Run the script again once you have confirmed the matches.'
        return
    }
    if ($plan.hierarchyConflicts -gt 0 -or $plan.milestoneConflicts -gt 0) {
        Write-Host 'Resolve the hierarchy or milestone conflicts shown in the preview and run the script again.'
        return
    }
    if (!$plan.createMilestone -and $plan.toCreate -eq 0 -and $plan.toLink -eq 0 -and
        $plan.toAttach -eq 0 -and $plan.toPlace -eq 0) {
        Write-Host 'There are no GitHub changes to apply.'
        return
    }

    $answer = Read-Host 'Type APPLY to perform the GitHub changes shown above, or press Enter to stop after the preview'
    if ($answer -cne 'APPLY') {
        Write-Host 'Preview complete. No GitHub issues were changed.'
        return
    }
    $env:GH_TOKEN = Get-GitHubToken -Config $config -Prompt 'GitHub token with write access to Issues and the target Project'
    & $node $engine apply $configPath $plan.planId @versionArguments
    if ($LASTEXITCODE -ne 0) { throw 'Sync stopped. Run the script again to review the current state.' }
} finally {
    $env:ADO_WORK_ITEMS_PAT = $previousAdoToken
    $env:GH_TOKEN = $previousGitHubToken
    if (Test-Path -LiteralPath $stagedPath) { Remove-Item -LiteralPath $stagedPath }
}
