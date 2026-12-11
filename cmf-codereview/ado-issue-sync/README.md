# Manual CodeReview issue sync

Run this tool locally to mirror one CodeReview release from an Azure DevOps (ADO) Epic into the **public** repository `criticalmanufacturing/cli-plugins`. ADO is read-only. Each interactive run shows a preview before any GitHub writes and requires an explicit `APPLY`.

**Review what will be public before applying:** new Issue titles come from ADO, and the Issue body includes the numeric ADO work item ID. ADO descriptions, acceptance criteria, private URLs and credentials are not copied. The tool does not keep titles or states synchronized after creation.

## Before the first run

1. On Windows, install **PowerShell 7.2 or later** and **Node.js 22 or later**. Open PowerShell and check `pwsh --version` and `node --version`. The tool uses built-in modules; there is no `npm install` step.
2. Obtain a local checkout of `cli-plugins` containing this tool and open a terminal at its root.
3. Identify the ADO organization (only the segment after `dev.azure.com/`), the exact project name, the numeric Epic ID and the release version (`X.Y.Z`). The Epic title must start with `cmf-codereview` followed by the version, for example `cmf-codereview v1.2.3 - Release scope`.
4. In Azure DevOps, open **User settings → Personal access tokens → New Token**. Select the organization that owns the Epic, set an expiry and grant only **Work Items (Read)**. Copy the PAT for the masked prompt. [Create an Azure DevOps PAT](https://learn.microsoft.com/en-us/azure/devops/organizations/accounts/use-personal-access-tokens-to-authenticate?view=azure-devops#create-a-pat)
5. Confirm that the `cmf-codereview` label and the open organization Project **Code Reviewer** (#9) are readable. The script reuses these; it plans to create the release milestone if it is missing.
6. Keep release JSON, mapping files, the identity key and exported reports in `cmf-codereview/ado-issue-sync/.private/`. Git ignores this directory, and the script creates it if needed. Alternatively, use an external directory with `-ConfigDirectory`. Do not commit or share these files, tokens or private ADO URLs.

For publishing, create a **fine-grained GitHub PAT** under **Settings → Developer settings → Personal access tokens → Fine-grained tokens**. Select `criticalmanufacturing` as the resource owner and `cli-plugins` as the repository. Grant **Issues: Read and write** under repository permissions and **Projects: Read and write** under organization permissions. Your account also needs permission to edit the relevant Issues and Project and push access to create or assign the milestone. If your organization requires token approval, complete it before applying. A GitHub token is optional for preview when the repository and Project are public. [Create a GitHub PAT](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens) · [Project API permissions](https://docs.github.com/en/rest/projects/items)

## Step-by-step: preview and apply

Run these examples from the root of `cli-plugins` in PowerShell. Replace `1.2.3` with the release to sync. The organization, project and Epic are prompted on the first interactive run for that version.

```powershell
$sync = ".\cmf-codereview\ado-issue-sync\Sync-AdoIssues.ps1"

# Show help without loading credentials or contacting either service
pwsh -File $sync -Help

# Start the preview; no GitHub writes occur unless you later type APPLY
pwsh -File $sync -Version 1.2.3
```

1. **Enter the source details and ADO PAT.** When prompted, supply the organization, project, Epic ID and read-only PAT. Input at the PAT prompt is masked. After a successful preview, an interactive run saves the version configuration and prompted PAT privately; subsequent runs load them.
2. **Review the plan.** Check the release, each public title and ID, issue type, milestone, Project and parent-child relationship. `CREATE`, `LINK`, `REUSE`, `SKIP` and conflict lines are explained below. The preview includes eligible Features, User Stories, Tasks, Bugs and Issues regardless of tags; `Removed` items are skipped and `Closed` items remain eligible.
3. **Reconcile existing Issues if prompted.** For each `RECONCILE GitHub #...`, compare the Issue with the ADO work item, including scope and acceptance criteria. Enter its ADO ID to map it, `GITHUB` if it has no counterpart in this Epic, or press Enter to leave it unresolved. Verify the ID belongs to this Epic and is not already mapped. A validated set of answers is saved and the plan is shown again; unresolved Issues block apply.
   The tool flags unclassified Issues in the release milestone and unverified public ID claims. It does **not** find every possible manual duplicate outside the milestone, so check GitHub for existing Issues before creating new ones. Preload confirmed mappings as described below if needed.
4. **Resolve conflicts and review again.** A different existing milestone or GitHub parent, or a missing eligible/mapped parent, blocks apply. Resolve the cause in the relevant system or private mapping, then rerun the preview. Do not change an existing association without checking both sides.
5. **Stop or publish.** Press Enter at the final prompt to stop with no GitHub writes. To publish the reviewed changes, type exactly `APPLY` and enter the GitHub PAT at the masked prompt if requested. The script recalculates the plan before writing and stops if it changed; rerun and review a new preview. If there are no changes, no apply prompt is shown.
6. **Verify the result.** Review the created or updated Issues, milestone, Project membership and sub-issue links on GitHub. Rerun the command to preview what remains; press Enter if no further writes are wanted. If a run fails partway through, completed writes are not rolled back: rerun the preview and review the remaining work before applying again. Run apply from only one machine at a time.

### Optional: export a private HTML preview

After an interactive run has saved the configuration, export the current plan and review descriptions, metadata and existing comments in a browser:

```powershell
pwsh -File $sync -Version 1.2.3 -PreviewFile 1.2.3-preview.html
```

The report is saved under `.private/` by default, replacing an existing file with the same name. Export exits before reconciliation or the `APPLY` prompt and performs no GitHub writes. A first-ever export can prompt for source details and a PAT but does **not** save the release configuration or prompted PAT; it may create the private directory and identity key. Use an interactive run first to save the configuration or reconcile Issues. Reports can contain Issue text and ADO IDs: keep them private.

### Other commands and parameters

```powershell
# Replace and save the ADO PAT during an interactive run
pwsh -File $sync -Version 1.2.3 -RefreshAdoPat

# Use an external directory for private files
pwsh -File $sync -Version 1.2.3 -ConfigDirectory 'C:\secure\ado-sync'

# Run local tests with simulated APIs; no real service writes
node --test .\cmf-codereview\ado-issue-sync\sync-ado-issues.test.mjs
```

| Parameter | What it does |
| --- | --- |
| `-Help` | Prints usage, parameters and examples. |
| `-Version` | Selects a version in `X.Y.Z` format. Omit it to answer at the prompt. |
| `-ConfigDirectory` | Sets the private settings folder. It must be `.private/` next to the script, a subdirectory of it, or a directory outside the repository. |
| `-PreviewFile` | Saves an HTML report and exits. A relative filename is saved in the configuration directory. An absolute path must be under `.private/` or outside the repository, with an existing parent directory. |
| `-RefreshAdoPat` | Prompts for a replacement ADO PAT, even if an existing PAT is available. Use an interactive run to save it. |

### Private settings and preloaded mappings

The script creates `<version>.json` in the private directory after the first successful interactive preview. It contains the release settings and reconciliation decisions; it is **not** a public artifact. The wrapper also maintains a shared `identity-key.txt` in the same directory.

[release.example.json](./release.example.json) shows the shape of a release configuration using fictional values and no credentials. It is for reference only: its identity key is a placeholder, so do not copy it as an actual release configuration. Run the interactive command instead; the script prompts for source details, generates or reuses the private identity key, and saves the configuration. Optional encrypted token fields are omitted from the example. Never add real settings, keys or tokens to the example file.

| Field | Meaning |
| --- | --- |
| `version` | Release in `X.Y.Z` format. It must match the selected version and determines the expected milestone title, `cmf-codereview X.Y.Z`. |
| `organization` | ADO organization name, not a URL; entered on the first run. |
| `project` | Exact ADO project name; entered on the first run. |
| `adoEpicId` | Positive numeric ID of the Epic for this release. The Epic's project, type and title are checked during preview. |
| `identityKey` | Private 64-character hexadecimal key used to recognize signed associations. Generated automatically and shared across releases. Keep it consistent with `identity-key.txt`; do not replace it when moving or editing the configuration. |
| `encryptedAdoPat` | ADO PAT encrypted with Windows DPAPI when entered at the masked prompt and saved by an interactive run. Do not put a plaintext PAT here. Optional when `ADO_WORK_ITEMS_PAT` is supplied or a PAT is entered at the prompt. |
| `encryptedGitHubToken` | Optional GitHub PAT encrypted with Windows DPAPI. The script reads it after `APPLY` if `GH_TOKEN` is not set; otherwise it prompts for a token. Do not put a plaintext PAT here. |
| `existingIssues` | Object mapping ADO work item IDs to GitHub issue **numbers**, for example `{ "12346": 42 }`. The ADO item must be in the current Epic hierarchy and the GitHub Issue must exist. Starts as `{}` when no mappings are preloaded. |
| `githubOnlyIssues` | Array of GitHub issue **numbers** confirmed to have no counterpart in this Epic, for example `[43, 44]`. The Issues must exist. Starts as `[]`. |
| `githubMilestoneNumber` | Optional positive GitHub milestone number. If found, it must have the expected title and be open; if absent or not found, the script looks up the expected title instead. |
| `includeEpic` | Optional boolean. `true` creates an Issue for the Epic if it is not already associated with one; when omitted or `false`, the milestone is the release root unless the Epic is already associated with an Issue. |

Each GitHub issue number can occur only once across `existingIssues` and `githubOnlyIssues`. Reconciliation prompts update these collections after the answers pass a new preview. If editing the JSON manually, keep valid JSON syntax, preserve the key and encrypted fields, and run another preview before applying. Back up the private files securely before editing.

To preload known mappings before the first interactive run, create the private directory if needed, then create `<version>-mapping.json` in it (for example, `1.2.3-mapping.json`). The example below associates ADO work item `12346` with GitHub Issue `#42`.

```json
{
  "adoEpicId": 12345,
  "existingIssues": { "12346": 42 }
}
```

For an existing version configuration, add verified mappings to `existingIssues` in `<version>.json` instead; the preload file is only read when that configuration does not yet exist. Run preview again after editing.

Keep the original `identity-key.txt` and an encrypted backup of the private configuration. The key is shared across releases and is needed to recognize existing signed associations; do not generate a replacement when moving to another machine. Windows DPAPI encrypts saved credentials for the Windows account and computer that saved them: re-enter the tokens on another account or machine. Use `-RefreshAdoPat` if the ADO token expires. `ADO_WORK_ITEMS_PAT`, when already set, supplies a PAT for that run without saving it. `GH_TOKEN`, when already set, is used for preview and apply and takes precedence over the JSON. [PowerShell credential encryption](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.security/convertfrom-securestring?view=powershell-7.5)

To supply the GitHub token in the private release JSON, run the following command and paste the encrypted result between the quotes of `"encryptedGitHubToken": ""`. The script reads this field after `APPLY`. Leave it blank if you prefer the masked token prompt.

```powershell
Read-Host 'GitHub token' -AsSecureString |
    ConvertFrom-SecureString |
    Set-Clipboard
```

## What the plan shows

- `CREATE` shows a new Issue based on the ADO title. `LINK` appends `Azure DevOps Work Item: <ID>` and a signed identifier to an existing description. `REUSE` means that association is already recorded. The numeric ID is visible on the public GitHub Issue. The link text contains no ADO URL or credentials.
- The plan shows milestone, label and Project changes. The script preserves other labels and Project memberships. An existing Issue in a different milestone is reported as a conflict.
- ADO work items in state `Removed` appear as `SKIP` and are excluded from GitHub changes; existing GitHub Issues are not deleted or closed. `Closed` work items remain eligible, but a newly created GitHub Issue is open.
- New issues use the GitHub type `Feature` for ADO Features, `Task` for User Stories and `Bug` for Bugs. Other new issues have no assigned type. The preview shows the planned issue type and leaves existing issue types intact.
- `ADD SUB-ISSUE` and `KEEP SUB-ISSUE` show the direct parent in the ADO hierarchy. A different existing GitHub parent, or a parent without an existing or planned Issue, blocks publishing. The milestone represents the Epic by default. To mirror the Epic as an Issue too, add its mapping to `existingIssues` or set `"includeEpic": true` in the private release JSON.

The script creates parents before their descendants. Completed associations, placements and sub-issue links are recognised on later runs.

## Troubleshooting

- **Authentication or access error (401/403/404):** check the token expiry, organization approval and access to the ADO project, repository and Project. Refresh the ADO PAT with `-RefreshAdoPat`; provide a valid GitHub PAT when prompted or via `GH_TOKEN`.
- **Rate limit:** wait for the interval shown by the script, then start with a new preview. An authenticated preview via `GH_TOKEN` can help when unauthenticated GitHub requests are limited.
- **Unresolved Issue or invalid mapping:** check the GitHub issue number and the ADO ID against this Epic. If a submitted mapping fails validation, correct it and rerun; answers from the failed reconciliation preview are not saved.
- **Different milestone or parent:** review the reported conflict and resolve it deliberately on GitHub or in the mapping. The tool will not automatically move an Issue from a different milestone or parent.
- **Changed plan or interrupted apply:** rerun the preview. Writes already completed are not rolled back; inspect the current GitHub state before confirming again.
- **Apply lock:** the local lock is at `%TEMP%\cmf-codereview-ado-sync.lock` on Windows. The script reclaims a lock after confirming its recorded process has exited. If it finds a legacy lock file without a verifiable owner, remove it manually only after checking that no sync is running.
