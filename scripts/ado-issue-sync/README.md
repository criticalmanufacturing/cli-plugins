# Manual Azure DevOps issue sync

Run this tool locally to mirror one release from an Azure DevOps (ADO) Epic into GitHub Issues. Keep one private JSON per project with shared settings and a `releases` object. Select the release with `-Version` when the file contains more than one. ADO is read-only. Each interactive run shows a preview before any GitHub writes and requires an explicit `APPLY`.

**Review what will be public before applying:** new Issue titles come from ADO, and the Issue body includes the numeric ADO work item ID. ADO descriptions, acceptance criteria, private URLs and credentials are not copied. The tool does not keep titles or states synchronized after creation.

## Quick start

If the setup below is already complete, run from the root of `cli-plugins`.

```powershell
$sync = ".\scripts\ado-issue-sync\Sync-AdoIssues.ps1"
$config = ".\scripts\ado-issue-sync\.private\codereview.json"
pwsh -File $sync -ConfigFile $config -Version 1.4.0
```

1. Review the preview. Enter the ADO PAT at the masked prompt if needed.
2. Answer any `RECONCILE` prompts and resolve any reported conflicts.
3. Type `APPLY` to publish, or press Enter to stop without GitHub changes.
4. Rerun the same command to confirm there is nothing left to apply.

## What the tool does not do

- It does not update titles, descriptions or states of Issues that already exist. The only change to an existing description is appending the ADO ID and signed identifier (`LINK`).
- It does not close, reopen, delete or move Issues, or remove labels, milestones, Project items or sub-issue links.
- It does not copy ADO descriptions, acceptance criteria, comments, assignees, iterations or tags.
- It does not write to Azure DevOps.
- It only runs when started manually. It has no schedule or CI trigger.

## Before the first run

1. On Windows, install **PowerShell 7.2 or later** and **Node.js 22 or later**. Open PowerShell and check `pwsh --version` and `node --version`. The tool uses built-in modules; there is no `npm install` step. The PowerShell script stops on other operating systems because it relies on Windows DPAPI to protect saved tokens, even if the tokens are supplied through environment variables.
2. Obtain a local checkout of `cli-plugins` containing this tool and open a terminal at its root.
3. Copy [release.example.json](release.example.json) to `scripts/ado-issue-sync/.private/<project>.json` (or a folder outside the repository) and fill in the ADO organization (only the segment after `dev.azure.com/`), exact project name, Epic ID, release version and GitHub destination. Replace the `identityKey` placeholder: reuse the original key if the destination repository was synced before, otherwise generate one with the command in [The private JSON](#the-private-json). Leave `encryptedAdoPat` and `encryptedGitHubToken` empty; the script fills in the ADO PAT after the first successful preview.
4. In Azure DevOps, open **User settings → Personal access tokens → New Token**. Select the organization that owns the Epic, set an expiry and grant only **Work Items (Read)**. Copy the PAT for the masked prompt. [Create an Azure DevOps PAT](https://learn.microsoft.com/en-us/azure/devops/organizations/accounts/use-personal-access-tokens-to-authenticate?view=azure-devops#create-a-pat)
5. Confirm that any configured labels and the target Project exist and are readable. The script can propose creation of the release milestone. If the milestone with the expected title already exists, it must be open and unique.
6. Keep the JSON and exported reports in the Git-ignored `scripts/ado-issue-sync/.private/` directory or in a folder outside the repository. Do not commit or share these files, tokens or private ADO URLs.

For publishing, create a **fine-grained GitHub PAT** under **Settings → Developer settings → Personal access tokens → Fine-grained tokens**. Select the owner and repository configured in the JSON. Grant **Issues: Read and write** for the repository and, if using a Project, **Projects: Read and write** for its organization. Your account also needs permission to edit those resources and push access to create or assign the milestone. Obtain organization approval for the token if required. The GitHub issue types `Feature`, `Task` and `Bug` must be available in the organization.

A GitHub token is optional for preview when the repository and Project are public. Without one, GitHub allows only 60 requests per hour, which a release with many Issues can use up quickly. Set `GH_TOKEN` for an authenticated preview. [Create a GitHub PAT](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens) · [Project API permissions](https://docs.github.com/en/rest/projects/items)

## Step-by-step: preview and apply

Run these examples from the root of `cli-plugins` in PowerShell. Point `$config` at the JSON for the project you want to sync.

```powershell
$sync = ".\scripts\ado-issue-sync\Sync-AdoIssues.ps1"
$config = ".\scripts\ado-issue-sync\.private\codereview.json"

# Show help without loading credentials or contacting either service
pwsh -File $sync -Help

# Start the preview; no GitHub writes occur unless you later type APPLY
pwsh -File $sync -ConfigFile $config -Version 1.4.0
```

1. **Enter the ADO PAT if prompted.** Input is masked. After a successful preview, an interactive run saves the encrypted PAT in the selected JSON.
2. **Review the plan.** Check the release, each public title and ID, issue type, milestone, Project and parent-child relationship. `CREATE`, `LINK`, `REUSE`, `SKIP` and conflict lines are explained below. The preview includes eligible Features, User Stories, Tasks, Bugs and Issues regardless of tags; `Removed` items are skipped and `Closed` items remain eligible.
3. **Reconcile existing Issues if prompted.** For each `RECONCILE GitHub #...`, compare the Issue with the ADO work item, including scope and acceptance criteria. Enter its ADO ID to map it, `GITHUB` if it has no counterpart in this Epic, or press Enter to leave it unresolved. Verify the ID belongs to this Epic and is not already mapped. A validated set of answers is saved and the plan is shown again; unresolved Issues block apply.
   The tool flags unclassified Issues in the release milestone and unverified public ID claims. It does **not** find every possible manual duplicate outside the milestone, so check GitHub for existing Issues before creating new ones. Preload confirmed mappings as described below if needed.
4. **Resolve conflicts and review again.** A different existing milestone or GitHub parent, or a missing eligible/mapped parent, blocks apply. Resolve the cause in the relevant system or private mapping, then rerun the preview. Do not change an existing association without checking both sides.
5. **Stop or publish.** Press Enter at the final prompt to stop with no GitHub writes. To publish the reviewed changes, type exactly `APPLY` and enter the GitHub PAT at the masked prompt if requested. The script recalculates the plan before writing and stops if it changed; rerun and review a new preview. If there are no changes, no apply prompt is shown.
6. **Verify the result.** Review the created or updated Issues, milestone, Project membership and sub-issue links on GitHub. Rerun the command to preview what remains; press Enter if no further writes are wanted. If a run fails partway through, completed writes are not rolled back: rerun the preview and review the remaining work before applying again. Run apply from only one machine at a time.

### Optional: export a private HTML preview

To review descriptions, metadata and existing comments in a browser, export the current plan.

```powershell
pwsh -File $sync -ConfigFile $config -Version 1.4.0 -PreviewFile 1.4.0-preview.html
```

The report is saved next to the selected JSON when given a relative filename. Export replaces a report with the same name and exits before reconciliation or `APPLY`. It performs no GitHub writes and leaves the JSON unchanged, even if a PAT was entered at the prompt. Keep reports private because they can contain Issue text and ADO IDs.

### Other commands and parameters

```powershell
# Replace and save the ADO PAT during an interactive run
pwsh -File $sync -ConfigFile $config -Version 1.4.0 -RefreshAdoPat

# Use an external directory for private files
pwsh -File $sync -ConfigFile 'C:\secure\ado-sync\example-project.json'

# Run local tests with simulated APIs; no real service writes
node --test .\scripts\ado-issue-sync\sync-ado-issues.test.mjs
```

| Parameter | What it does |
| --- | --- |
| `-Help` | Prints usage, parameters and examples. |
| `-ConfigFile` | **Required.** Selects the project JSON. It must be an existing `.json` file under `.private/` next to the script or outside the repository. |
| `-Version` | Selects a release by key, such as `1.4.0`. Required when the JSON contains more than one release. |
| `-PreviewFile` | Saves an HTML report and exits. A relative filename is saved next to the config. An absolute path must be under `.private/` or outside the repository, with an existing parent directory. |
| `-RefreshAdoPat` | Prompts for a replacement ADO PAT, even if an existing PAT is available. Use an interactive run to save it. |

### The private JSON

[release.example.json](release.example.json) shows the complete configuration with fictional data. Put the real values only in your private copy. Keep the project settings at the root and put the Epic ID, milestone overrides and issue mappings under the appropriate version in `releases`. Encrypted tokens can be shared at the root or overridden for an individual release.

| Field | Meaning |
| --- | --- |
| `name`, `releases` | Project display name and release settings keyed by version in `X.Y.Z` format. |
| `azureDevOps.organization`, `azureDevOps.project` | ADO organization name and exact project name. |
| `azureDevOps.epicTitlePrefix`, `expectedEpicTitle` | The Epic title must equal the prefix or start with the prefix followed by a space; `{version}` is replaced by the release version. The comparison is exact and case-sensitive. To require an exact title instead, set `expectedEpicTitle` in the release. |
| `adoEpicId` | Positive numeric ID of the Epic for this release. The Epic's project, type and title are checked during preview. |
| `github.repository` | Destination repository in `owner/repo` format. |
| `github.labels`, `github.project` | Existing labels and the Project's owner, number and title. The Project owner must be an organization; user-owned Projects are not supported. Use `[]` for no labels or `null` for no Project. |
| `github.milestoneTitle`, `githubMilestoneTitle` | Milestone title or a format such as `Example {version}`. Optionally use `githubMilestoneTitle` in a release to override the title for that release; it also accepts `{version}`. |
| `github.authenticatedPreview` | Set to `true` for a private destination so that the script reads the saved GitHub token or prompts for one before preview. |
| `identityKey` | Private 64-character hexadecimal key used to recognise signed associations. Reuse the same key across release JSONs sharing a destination repository. |
| `encryptedAdoPat` | ADO PAT encrypted with Windows DPAPI when entered at the masked prompt and saved by an interactive run. Keep it at the root to share it across releases, or set it in a release to override it there; a replacement is saved at the level where the PAT is defined. Do not put a plaintext PAT here. Optional when `ADO_WORK_ITEMS_PAT` is supplied or a PAT is entered at the prompt. |
| `encryptedGitHubToken` | Optional GitHub PAT encrypted with Windows DPAPI. The script reads it after `APPLY`, or before preview when `github.authenticatedPreview` is enabled. `GH_TOKEN` takes precedence. |
| `existingIssues` | Object mapping ADO work item IDs to GitHub issue **numbers**, for example `{ "12346": 42 }`. The ADO item must be in the current Epic hierarchy and the GitHub Issue must exist. Starts as `{}` when no mappings are preloaded. |
| `githubOnlyIssues` | Array of GitHub issue **numbers** confirmed to have no counterpart in this Epic, for example `[43, 44]`. The Issues must exist. Starts as `[]`. |
| `githubMilestoneNumber` | Optional positive GitHub milestone number. If found, it must have the expected title and be open; if absent or not found, the script looks up the expected title instead. |
| `includeEpic` | Optional boolean. `true` creates an Issue for the Epic if it is not already associated with one; when omitted or `false`, the milestone is the release root unless the Epic is already associated with an Issue. |

Each GitHub issue number can occur only once across `existingIssues` and `githubOnlyIssues`. Reconciliation prompts update these collections after the answers pass a new preview. If editing the JSON manually, keep valid JSON syntax, preserve the key and encrypted fields, and run another preview before applying. Back up the private files securely before editing.

Keep an encrypted backup of the private JSON. The identity key lets later runs recognise existing associations. If this repository has already been synced, reuse its original key. For a repository with no existing associations, generate a key locally and paste it into `identityKey`.

```powershell
[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant() | Set-Clipboard
```

Windows DPAPI encrypts saved credentials for the Windows account and computer that saved them. Re-enter the tokens on another account or machine. Use `-RefreshAdoPat` if the ADO token expires. `ADO_WORK_ITEMS_PAT`, when already set, supplies a PAT for that run without saving it. `GH_TOKEN`, when already set, is used for preview and apply. [PowerShell credential encryption](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.security/convertfrom-securestring?view=powershell-7.5)

To supply the GitHub token in the private release JSON, run the following command and paste the encrypted result between the quotes of `"encryptedGitHubToken": ""`. Leave it blank if you prefer the masked prompt.

```powershell
Read-Host 'GitHub token' -AsSecureString |
    ConvertFrom-SecureString |
    Set-Clipboard
```

## Starting a new release

Add a version under `releases` in the existing project JSON. Set its Epic ID and any milestone override. Start its reconciliation collections with `{}` and `[]`, then add confirmed mappings for the new release. Pass the same file with `-ConfigFile` and select the new version with `-Version`. The root `identityKey` and a root `encryptedAdoPat` are reused, so the new release needs no new key or PAT.

## What the plan shows

### Example preview

Illustrative output for a new release, using fictional IDs and titles:

```text
PREVIEW | cmf-codereview 1.2.3 (new milestone)

Source: ADO Epic #12345 | cmf-codereview v1.2.3 - Release scope
Destination: criticalmanufacturing/cli-plugins | Project: Code Reviewer | Labels: cmf-codereview
CREATE MILESTONE cmf-codereview 1.2.3
SKIP ADO 12350 | State: Removed
CREATE ADO 12346 → Example feature | Type: Feature | Milestone: cmf-codereview 1.2.3 | Label: cmf-codereview
CREATE ADO 12347 → Example story | Type: Task | Milestone: cmf-codereview 1.2.3 | Label: cmf-codereview
ADD TO PROJECT new issue for ADO 12346 → Code Reviewer
ADD TO PROJECT new issue for ADO 12347 → Code Reviewer
ADD SUB-ISSUE new issue for ADO 12346 → new issue for ADO 12347

Reused: 0 | To link: 0 | To create: 2 | Skipped: 2 | Unreconciled: 0
Sub-issue links to add: 1 | Existing: 0 | Conflicts: 0
Type APPLY to perform the GitHub changes shown above, or press Enter to stop after the preview:
```

### Body of a created Issue

Every new Issue has the following public description, with no other ADO content:

```markdown
This issue tracks work for CodeReview 1.2.3.

Azure DevOps Work Item: 12346

<!-- codereview-ado-sync:<key id>:<signed identifier> -->
```

The last line is an HTML comment. GitHub hides it in the rendered Issue, but it is visible in the Markdown source. It contains an HMAC of the ADO source, not the organization, project or any credential. Do not edit or remove these two lines; later runs use them to recognize the association.

### Plan lines

| Line | Meaning |
| --- | --- |
| `CREATE MILESTONE` | The release milestone does not exist and will be created. |
| `REUSE ADO … → GitHub #…` | The association is already recorded on the Issue. No description change. |
| `LINK ADO … → GitHub #…` | A mapped existing Issue will have the ADO ID and signed identifier appended to its description. The rest of the description is kept. |
| `CREATE ADO … → <title>` | A new Issue will be created with the shown title, type, milestone and label. |
| `SKIP ADO … \| State: Removed` | The work item is `Removed` in ADO and is ignored. |
| `ASSIGN MILESTONE` | An existing Issue without a milestone will be assigned to the release milestone. |
| `ADD LABEL` | The configured label will be added to an existing Issue. Other labels are kept. |
| `ADD TO PROJECT` | The Issue will be added to the configured Project. |
| `ADD SUB-ISSUE parent → child` | The direct ADO parent–child relationship will be created on GitHub. |
| `KEEP SUB-ISSUE parent → child` | The relationship already exists on GitHub. |
| `MILESTONE CONFLICT` | An associated Issue belongs to a different milestone. Blocks apply. |
| `HIERARCHY CONFLICT` | The Issue has a different GitHub parent, or its ADO parent has no existing or planned Issue. Blocks apply. |
| `RECONCILE GitHub #…` | An unclassified Issue in the release milestone, or an Issue whose description declares the ID of a work item that would otherwise be created. Blocks apply until mapped or marked `GITHUB`. |

### Summary lines

| Counter | Meaning |
| --- | --- |
| `Reused` | ADO items already associated with an Issue that needs no description change. |
| `To link` | Mapped Issues that will receive the ADO ID and signed identifier. |
| `To create` | New Issues to create. |
| `Skipped` | `Removed` work items plus work items of unsupported types, such as Test Case. Only `Removed` items have their own `SKIP` line; unsupported types are only counted. The Epic is not counted. |
| `Unreconciled` | Issues waiting for a `RECONCILE` answer. |
| `Sub-issue links to add / Existing / Conflicts` | Planned, already present and blocking parent–child relationships. |

### Rules

- `LINK` appends `Azure DevOps Work Item: <ID>` and a signed identifier to an existing description. The numeric ID is visible on the public GitHub Issue. The link text contains no ADO URL or credentials.
- The script preserves other labels and Project memberships. An existing Issue in a different milestone is reported as a conflict.
- ADO work items in state `Removed` are excluded from GitHub changes; existing GitHub Issues are not deleted or closed. `Closed` work items remain eligible, but a newly created GitHub Issue is open.
- New issues use the GitHub type `Feature` for ADO Features, `Task` for User Stories and `Bug` for Bugs. Other new issues have no assigned type. The preview shows the planned issue type and leaves existing issue types intact.
- `ADD SUB-ISSUE` and `KEEP SUB-ISSUE` show the direct parent in the ADO hierarchy. The milestone represents the Epic by default. To mirror the Epic as an Issue too, add its mapping to `existingIssues` or set `"includeEpic": true` in the private release JSON.

The script creates parents before their descendants. Completed associations, placements and sub-issue links are recognised on later runs.

### Apply output

After `APPLY`, the script prints the plan again with an `APPLY |` header, then one line per completed write:

| Line | Meaning |
| --- | --- |
| `CREATED MILESTONE <title> (#n)` | The milestone was created. |
| `LINKED ADO … → GitHub #n` | The existing description was updated. |
| `CREATED ADO … → GitHub #n` | A new Issue was created. |
| `ASSIGNED MILESTONE #n` / `ADDED LABEL #n` / `ADDED TO PROJECT #n` | Placement was completed. |
| `ADDED SUB-ISSUE #parent → #child` | The relationship was created. |

The writes run in this order: milestone, description links, new Issues, placement, sub-issues. If the script stops with an error, the lines printed before it show what was completed.

## Troubleshooting

| Message | Cause and fix |
| --- | --- |
| `Pass -ConfigFile ...` / `Choose an existing private .json configuration file.` | Pass the path to an existing project JSON with `-ConfigFile`. |
| `Choose the Git-ignored .private directory or a directory outside the repository.` | Move the JSON to `.private/` or outside the repository. |
| `Select a release with -Version. Available versions: ...` | The JSON has several releases, or the requested version is not one of them. Pass one of the listed versions. |
| `The config must specify ...` | The named field is missing or invalid. Compare it with [release.example.json](release.example.json) and the field table above. |
| `Set identityKey to a 64-digit hexadecimal key ...` | Replace the placeholder with the original key for the repository, or generate a new one if the repository has never been synced. |
| `... failed (HTTP 401/403/404)` | Token expired, not approved by the organization, or missing access to the ADO project, repository or Project. Refresh the ADO PAT with `-RefreshAdoPat`; supply a valid GitHub PAT when prompted or through `GH_TOKEN`. |
| `... failed (HTTP 429)` or `Rate limit reached` | Wait for the interval shown, then start with a new preview. Set `GH_TOKEN` or `github.authenticatedPreview` for authenticated previews. |
| `Expected the existing <label> label.` | A label in `github.labels` is missing from the repository. Create it on GitHub or remove it from the JSON; the script does not create labels. |
| `Expected the open GitHub Project "<title>" (#n).` | The Project is missing, closed, owned by a user, not visible to the token, or its title or number differs from `github.project`. |
| `Expected one open GitHub milestone titled ...` | A milestone with the expected title is closed, or more than one exists. Reopen or rename the extra milestone on GitHub. |
| `The configured Azure DevOps Epic does not match the expected release title.` | Check the Epic ID, title prefix and exact title override in the JSON. |
| `Work item N has an invalid GitHub issue title.` | The ADO title is empty, longer than 256 characters, or contains control or invisible formatting characters (some emojis include these). Fix the title in ADO; the whole preview stops until then. |
| `An existing mapping points outside the current Epic or to a missing GitHub issue.` | An entry in `existingIssues` has a wrong ADO ID or Issue number. Correct the private JSON. |
| `A GitHub-only entry points to a missing issue.` | A number in `githubOnlyIssues` does not exist. Correct the private JSON. |
| `GitHub #N has a conflicting Azure DevOps work item ID.` | The Issue description already declares a different `Azure DevOps Work Item:` ID than its mapping. Check which is correct and fix the description or the mapping. |
| `The sync markers use a different key.` | Restore the original `identityKey` used for that repository. |
| `A GitHub issue has a conflicting Azure DevOps sync identifier.` | An Issue's signed identifier contradicts the private mapping or `githubOnlyIssues`. Review that Issue and the mapping. |
| `The plan changed since preview.` / `GitHub #N changed since planning.` | ADO or GitHub changed after the preview. Rerun and review the new plan. |
| `GitHub created #N without the requested ... type/label/milestone.` | The Issue exists, but GitHub ignored part of the request, usually because of missing permissions or unavailable issue types. Fix the cause, then rerun; the new Issue is recognised by its signed identifier and any missing Project placement is planned again. Later runs do not change the type of an existing Issue, so set a missing type manually on GitHub. |
| `Another apply owns the lock at ...` | Another apply is running on this machine. The lock is shared by all project JSONs, so wait for it to finish even if it syncs a different project. |
| `Cannot verify the owner of the old apply lock at ...` | A lock from an older version without an owner remains in `%TEMP%\cmf-codereview-ado-sync.lock`. Remove it manually only after confirming that no sync is running. The script reclaims locks whose recorded process has exited. |
| `This script requires Windows ...` | The PowerShell script only runs on Windows. See [For maintainers](#for-maintainers) to run the engine directly. |

- **Unresolved Issue or invalid mapping during reconciliation:** check the GitHub issue number and the ADO ID against this Epic. If a submitted mapping fails validation, correct it and rerun; answers from the failed reconciliation preview are not saved.
- **Different milestone or parent:** resolve the conflict deliberately on GitHub or in the mapping. The tool will not move an Issue from a different milestone or parent.
- **Interrupted apply:** completed writes are not rolled back. Rerun the preview and inspect the current GitHub state before confirming again.

## For maintainers

| File | Role |
| --- | --- |
| `Sync-AdoIssues.ps1` | Interactive Windows wrapper: prompts, private configuration, DPAPI tokens, reconciliation and the `APPLY` confirmation. |
| `sync-ado-issues.mjs` | Node.js engine: reads ADO and GitHub, builds the plan and plan ID, and performs the GitHub writes. |
| `sync-ado-issues-preview.mjs` | Writes the private HTML report and validates its path. |
| `sync-ado-issues-lock.mjs` | Local apply lock with owner process recovery. |
| `sync-ado-issues.test.mjs` | Tests with simulated ADO and GitHub APIs. |
| `release.example.json` | Fictional example of a project JSON with one release. |

The engine can run without the wrapper, for example for debugging. It reads the tokens from `ADO_WORK_ITEMS_PAT` and `GH_TOKEN`, and expects a complete configuration that includes `identityKey`:

```powershell
$engine = ".\scripts\ado-issue-sync\sync-ado-issues.mjs"

# Print the plan and its plan ID
node $engine preview <private-config.json> --version 1.2.3

# Machine-readable plan, optionally with an HTML report
node $engine preview <private-config.json> --version 1.2.3 --json --report <private-report.html>

# Apply exactly the reviewed plan; stops if the plan changed
node $engine apply <private-config.json> <plan-id> --version 1.2.3
```

Direct use skips the wrapper's prompts and confirmation, so review the preview before passing its plan ID to `apply`. Keep the configuration and report paths private. The tests run with `node --test .\scripts\ado-issue-sync\sync-ado-issues.test.mjs` and make no real service calls.
