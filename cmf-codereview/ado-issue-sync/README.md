# Manual CodeReview issue sync

Run this tool locally to mirror one CodeReview release from an Azure DevOps (ADO) Epic into the **public** repository `criticalmanufacturing/cli-plugins`. ADO is read-only. Each interactive run shows a preview before any GitHub writes and requires an explicit `APPLY`.

**Review what will be public before applying:** new Issue titles come from ADO, and the Issue body includes the numeric ADO work item ID. ADO descriptions, acceptance criteria, private URLs and credentials are not copied. The tool does not keep titles or states synchronized after creation.

## Quick start

If the setup below is already complete, run from the root of `cli-plugins`:

```powershell
$sync = ".\cmf-codereview\ado-issue-sync\Sync-AdoIssues.ps1"
pwsh -File $sync -Version 1.2.3
```

1. Review the preview. On the first run for a version, answer the prompts for the ADO organization, project, Epic ID and PAT.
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
3. Identify the ADO organization (only the segment after `dev.azure.com/`), the exact project name, the numeric Epic ID and the release version (`X.Y.Z`). The Epic title must start with `cmf-codereview`, followed by whitespace and the version, for example `cmf-codereview v1.2.3 - Release scope`. The `v` is optional and letter case is ignored. `cmf-codereview 1.2.3` also matches, but `cmf-codereview v1.2.30` and `cmf-codereview-1.2.3` do not.
4. In Azure DevOps, open **User settings → Personal access tokens → New Token**. Select the organization that owns the Epic, set an expiry and grant only **Work Items (Read)**. Copy the PAT for the masked prompt. [Create an Azure DevOps PAT](https://learn.microsoft.com/en-us/azure/devops/organizations/accounts/use-personal-access-tokens-to-authenticate?view=azure-devops#create-a-pat)
5. Confirm that the `cmf-codereview` label and the open organization Project **Code Reviewer** (#9) exist and are readable. The script never creates the label or the Project, and preview fails if either is missing. The script does plan to create the release milestone if it is missing. If a milestone with the expected title exists, it must be open, and there must be only one.
6. Keep release JSON, mapping files, the identity key and exported reports in `cmf-codereview/ado-issue-sync/.private/`. Git ignores this directory, and the script creates it if needed. Alternatively, use an external directory with `-ConfigDirectory`. Do not commit or share these files, tokens or private ADO URLs.

For publishing, create a **fine-grained GitHub PAT** under **Settings → Developer settings → Personal access tokens → Fine-grained tokens**. Select `criticalmanufacturing` as the resource owner and `cli-plugins` as the repository. Grant **Issues: Read and write** under repository permissions and **Projects: Read and write** under organization permissions. Your account also needs permission to edit the relevant Issues and Project and push access to create or assign the milestone. If your organization requires token approval, complete it before applying. If the organization does not allow fine-grained tokens, a classic PAT with the `repo` and `project` scopes also works; use the shortest practical expiry. The GitHub issue types `Feature`, `Task` and `Bug` must be available in the organization so that new Issues can receive their type.

A GitHub token is optional for preview when the repository and Project are public. Without one, GitHub allows only 60 requests per hour, which a release with many Issues can use up quickly. Set `GH_TOKEN` for an authenticated preview. [Create a GitHub PAT](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens) · [Project API permissions](https://docs.github.com/en/rest/projects/items)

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

## Starting a new release

Each release has its own `<version>.json`, and all releases share `identity-key.txt`. To sync the next release:

1. Create the ADO Epic for the new version with a matching title (see [Before the first run](#before-the-first-run)).
2. If some Issues were already created manually for the release, optionally preload their mappings in `<version>-mapping.json`.
3. Run `pwsh -File $sync -Version <new version>` and enter the source details when prompted. The script reuses the existing identity key and creates a new configuration after the first successful preview. The ADO PAT is saved per release, so enter it again or set `ADO_WORK_ITEMS_PAT`.
4. Continue with the normal [step-by-step](#step-by-step-preview-and-apply) flow.

Do not reuse or rename another release's JSON; its Epic, version and mappings belong to that release.

## What the plan shows

### Example preview

Illustrative output for a new release, using fictional IDs and titles:

```text
Loaded the private configuration for version 1.2.3.
PREVIEW | cmf-codereview 1.2.3 (new milestone)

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
This issue tracks a CodeReview 1.2.3 work item.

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
| `ADD LABEL` | `cmf-codereview` will be added to an existing Issue. Other labels are kept. |
| `ADD TO PROJECT` | The Issue will be added to the Code Reviewer Project. |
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
| `... failed (HTTP 401/403/404)` | Token expired, not approved by the organization, or missing access to the ADO project, repository or Project. Refresh the ADO PAT with `-RefreshAdoPat`; supply a valid GitHub PAT when prompted or through `GH_TOKEN`. |
| `... failed (HTTP 429)` or `Rate limit reached` | Wait for the interval shown, then start with a new preview. Set `GH_TOKEN` for authenticated previews. |
| `Expected the existing cmf-codereview label.` | The label is missing from the repository. Ask a maintainer to create it; the script does not create labels. |
| `Expected the open GitHub Project "Code Reviewer" (#9).` | The Project is missing, closed or not visible to the token. |
| `Expected one open GitHub milestone titled ...` | A milestone with the expected title is closed, or more than one exists. Reopen or rename the extra milestone on GitHub. |
| `The configured Azure DevOps Epic does not match the CodeReview release.` | The Epic ID is wrong, the item is not an Epic, or its title does not start with `cmf-codereview [v]X.Y.Z`. Fix the Epic title or `adoEpicId`. |
| `Work item N has an invalid GitHub issue title.` | The ADO title is empty, longer than 256 characters, or contains control or invisible formatting characters (some emojis include these). Fix the title in ADO; the whole preview stops until then. |
| `An existing mapping points outside the current Epic or to a missing GitHub issue.` | An entry in `existingIssues` has a wrong ADO ID or Issue number. Correct the private JSON. |
| `A GitHub-only entry points to a missing issue.` | A number in `githubOnlyIssues` does not exist. Correct the private JSON. |
| `GitHub #N has a conflicting Azure DevOps work item ID.` | The Issue description already declares a different `Azure DevOps Work Item:` ID than its mapping. Check which is correct and fix the description or the mapping. |
| `The sync markers use a different key.` / `The release identity key differs from the shared key.` | `identity-key.txt` was replaced or lost. Restore the original key from your backup; do not generate a new one. |
| `A GitHub issue has a conflicting Azure DevOps sync identifier.` | An Issue's signed identifier contradicts the private mapping or `githubOnlyIssues`. Review that Issue and the mapping. |
| `The plan changed since preview.` / `GitHub #N changed since planning.` | ADO or GitHub changed after the preview. Rerun and review the new plan. |
| `GitHub created #N without the requested ... type/label/milestone.` | The Issue exists, but GitHub ignored part of the request, usually because of missing permissions or unavailable issue types. Fix the cause, then rerun; the new Issue is recognised by its signed identifier and any missing Project placement is planned again. Later runs do not change the type of an existing Issue, so set a missing type manually on GitHub. |
| `Another apply owns the lock at ...` | Another apply is running on this machine. Wait for it to finish. |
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
| `release.example.json` | Fictional example of the release configuration. |

The engine can run without the wrapper, for example for debugging. It reads the tokens from `ADO_WORK_ITEMS_PAT` and `GH_TOKEN`, and expects a complete configuration that includes `identityKey`:

```powershell
$engine = ".\cmf-codereview\ado-issue-sync\sync-ado-issues.mjs"

# Print the plan and its plan ID
node $engine preview <private-config.json>

# Machine-readable plan, optionally with an HTML report
node $engine preview <private-config.json> --json --report <private-report.html>

# Apply exactly the reviewed plan; stops if the plan changed
node $engine apply <private-config.json> <plan-id>
```

Direct use skips the wrapper's prompts and confirmation, so review the preview before passing its plan ID to `apply`. Keep the configuration and report paths private. The tests run with `node --test .\cmf-codereview\ado-issue-sync\sync-ado-issues.test.mjs` and make no real service calls.
