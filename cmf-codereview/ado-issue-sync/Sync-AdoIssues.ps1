<#
.SYNOPSIS
Plans and applies a manual Azure DevOps to GitHub issue sync for one CodeReview release.

.DESCRIPTION
Reads the selected Azure DevOps Epic and previews GitHub issues, milestones, labels,
Project membership and sub-issue links. Type APPLY at the final prompt to write to
GitHub, or press Enter to exit. Azure DevOps is read-only. See the README in this
directory for setup, credentials and examples. An encryptedGitHubToken in the private
release JSON can be used after confirmation.

.PARAMETER ConfigDirectory
Directory for private settings, mappings and the shared identity key. Defaults to
the Git-ignored .private directory next to the script. An external directory is also supported.

.PARAMETER RefreshAdoPat
Prompts for a replacement Azure DevOps PAT. An interactive run saves it encrypted
after a successful preview.

.PARAMETER Version
CodeReview release in X.Y.Z format. The script prompts if you omit it.

.PARAMETER PreviewFile
Exports an HTML report and exits without asking to apply changes. A relative filename
is saved under the configuration directory. Use .private or a directory outside the repository.

.PARAMETER Help
Shows command help and exits without loading credentials or contacting either service.

.EXAMPLE
pwsh -File .\Sync-AdoIssues.ps1 -Help

.EXAMPLE
pwsh -File .\Sync-AdoIssues.ps1 -Version 1.4.0

.EXAMPLE
pwsh -File .\Sync-AdoIssues.ps1 -Version 1.4.0 -PreviewFile 1.4.0-preview.html
#>

#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$ConfigDirectory = (Join-Path $PSScriptRoot '.private'),
    [switch]$RefreshAdoPat,
    [string]$Version,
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

function Read-Value {
    param([string]$Prompt)
    do {
        $value = (Read-Host $Prompt).Trim()
    } until ($value)
    return $value
}

function Read-Number {
    param([string]$Prompt)
    do {
        $number = 0
        $valid = [int]::TryParse((Read-Host $Prompt), [ref]$number) -and $number -gt 0
    } until ($valid)
    return $number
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

function Show-Preview {
    param([string]$Path)
    $arguments = @('preview', $Path, '--json')
    if ($PreviewFile) { $arguments += @('--report', $PreviewFile) }
    $output = & $node $engine @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Preview failed.' }

    $plan = $output | ConvertFrom-Json
    foreach ($line in $plan.lines) { Write-Host $line }
    return $plan
}

if (!$IsWindows) { throw 'This script requires Windows to encrypt the saved Azure DevOps PAT.' }

$node = (Get-Command node -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$engine = Join-Path $PSScriptRoot 'sync-ado-issues.mjs'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$ignoredRoot = Join-Path $PSScriptRoot '.private'
$privateRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ConfigDirectory))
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

if (!$version) { $version = Read-Value 'CodeReview version (for example, 1.3.0)' }
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Enter the version in X.Y.Z format.' }

$null = New-Item -ItemType Directory -Path $privateRoot -Force
$configPath = Join-Path $privateRoot "$version.json"
$keyPath = Join-Path $privateRoot 'identity-key.txt'
$existingConfig = Test-Path -LiteralPath $configPath

if ($existingConfig) {
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json -AsHashtable
    if ($config.version -ne $version) { throw 'The private configuration does not match the selected version.' }
    Write-Host "Loaded the private configuration for version $version."
} else {
    $config = @{
        version = $version
        organization = Read-Value 'Azure DevOps organization (the segment after dev.azure.com/)'
        project = Read-Value 'Azure DevOps project name'
        encryptedGitHubToken = ''
        existingIssues = @{}
        githubOnlyIssues = @()
    }
    # Seed the release with verified mappings for issues that were created manually.
    $mappingPath = Join-Path $privateRoot "$version-mapping.json"
    if (Test-Path -LiteralPath $mappingPath) {
        $preset = Get-Content -LiteralPath $mappingPath -Raw | ConvertFrom-Json -AsHashtable
        $config.adoEpicId = $preset.adoEpicId
        $config.githubMilestoneNumber = $preset['githubMilestoneNumber']
        $config.existingIssues = $preset.existingIssues
        Write-Host "Loaded the existing issue mappings for version $version from the private file."
    } else {
        $config.adoEpicId = Read-Number 'Azure DevOps Epic ID'
    }
}

if (Test-Path -LiteralPath $keyPath) {
    $identityKey = (Get-Content -LiteralPath $keyPath -Raw).Trim()
    if ($existingConfig -and $config.identityKey -ne $identityKey) {
        throw 'The release identity key differs from the shared key. Restore the original key.'
    }
} elseif ($existingConfig) {
    $identityKey = $config.identityKey
} else {
    $identityKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
}
if ($identityKey -notmatch '^[0-9a-f]{64}$') { throw 'The private identity key has an invalid format.' }
$config.identityKey = $identityKey
if (!(Test-Path -LiteralPath $keyPath)) {
    $identityKey | Set-Content -LiteralPath $keyPath -Encoding utf8NoBOM -NoNewline
}

# Validate changes with a preview before replacing the saved configuration.
$stagedPath = Join-Path $privateRoot ([guid]::NewGuid().ToString() + '.json')
$previousAdoToken = $env:ADO_WORK_ITEMS_PAT
$previousGitHubToken = $env:GH_TOKEN
try {
    $env:ADO_WORK_ITEMS_PAT = Get-AdoToken -Config $config -Refresh:$RefreshAdoPat

    $config | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $stagedPath -Encoding utf8NoBOM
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
            $config | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $stagedPath -Encoding utf8NoBOM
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
    if (!$env:GH_TOKEN) {
        $secret = $null
        if ($config['encryptedGitHubToken']) {
            try {
                $secret = ConvertTo-SecureString -String $config['encryptedGitHubToken']
            } catch {
                Write-Warning 'Windows could not decrypt the saved GitHub token. Enter a token for this run.'
            }
        }
        if ($null -eq $secret) {
            $secret = Read-Secret 'GitHub token with write access to Issues and organization Projects'
        }
        try {
            $env:GH_TOKEN = ConvertFrom-SecureString -SecureString $secret -AsPlainText
        } finally {
            $secret.Dispose()
        }
    }

    & $node $engine apply $configPath $plan.planId
    if ($LASTEXITCODE -ne 0) { throw 'Sync stopped. Run the script again to review the current state.' }
} finally {
    $env:ADO_WORK_ITEMS_PAT = $previousAdoToken
    $env:GH_TOKEN = $previousGitHubToken
    if (Test-Path -LiteralPath $stagedPath) { Remove-Item -LiteralPath $stagedPath }
}
