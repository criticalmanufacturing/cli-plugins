# PR deployment and DEE reference validation

The reviewer validates literal `UseReference(assembly, namespace)` declarations in `DeeDevBase`
methods and checks new deployment content against its owning Data package version.

## DEE references

Restore the DEE project and its project references before scanning. The reviewer uses owning-project
sources, restored dependency metadata and literal `UseReference(assembly, namespace)` declarations.
It does not execute analyzed code.

- `DeeInvalidReference` (High): a declared namespace is known but unavailable from the supplied references.
- `DeeMissingReference` (High): a bound usage requires an import or assembly that is not supplied.
- `DeeReferenceUnresolved` (Medium): required metadata or arguments cannot be resolved. This is a
  validation limitation, not proof of an invalid reference.

An unused C# `using` alone does not require a declaration. Assembly-only declarations, fully qualified
usages and an empty declaration are supported. The check covers direct `DeeDevBase` classes and
`DeeActionCode`/`DeeTestCondition` methods. Generated source, dynamic imports and complete MSBuild
evaluation are outside its scope.

The restored workspace may differ from the deployment environment. Missing defaults or unsupported
metadata remain unresolved. The analysis currently considers complete method bodies; differences
between analyzed and deployed regions or accepted declaration syntax can cause missed findings or
false positives. Deployment-specific configuration requires separate validation.

## Added deployment content

Pass **both** lists when scanning a PR:

```bash
cmf-codereview scan --repository-root . \
  --changed-files-list changed-files.txt \
  --added-files-list added-files.txt \
  --output findings.json
```

Both files contain one repository-relative (or absolute in-repository) path per line. The added
list must describe added **or renamed** destinations, not all modified files. An empty list is valid.
Without the added list, deployment version validation is skipped; the reviewer warns when a PR
changed-file list was provided without it. It never guesses that historical edits are new files.

`DeploymentVersionMismatch` (High) compares the new file's folder version with the owning Data
package's `cmfpackage.json` version from the checked-out PR head. Content is classified from
`contentToPack`: `MasterData`, `EntityTypes`, `ProcessRulesPre`, and `ProcessRulesPost`. This supports
Before/After and EntityTypes/EntityTypesAttributes folders. Unversioned content such as Services
and untouched historical folders are excluded. An unreadable manifest or missing version produces
`DeploymentVersionUnresolved` (Medium).

For a package version `2.61.0`, a new `MasterData/2.60.0/data.json` or
`DEEs/ProcessRules/2.60.0/After/Rule.cs` is flagged with the expected destination under `2.61.0`.
The metadata finding is placed at line 1 of the new file. This repository-level check uses the
explicit added-file list, independently of the C# `--roots` selection, so MasterData-only PRs work.

All new diagnostics participate in rule enable/severity configuration, suppression/baselines where
applicable, `--fail-on`, and the existing JSON, HTML, Markdown and SARIF outputs.

## Changes to the Bash PR-Changes task

Apply these edits to the consuming project's Bash PR-Changes task
once `CmfCodeReviewVersion` selects a published version containing this feature. Keep findings in
JSON for the existing inline-comment consumer. Restore/build must precede reference validation;
the reviewer does not perform restores or acquire feed credentials.

**1. Add a path and generate the new-file list beside the existing changed-file list:**

```bash
addedFilesPath="$(Agent.TempDirectory)/codereview-added-files.txt"
git -c core.quotepath=off diff --name-only --diff-filter=AR --find-renames \
    "origin/${targetBranch}...HEAD" > "$addedFilesPath"
```

Use the same merge-base range for both lists. Rename detection ensures that version-folder moves
are checked using their destination path. `--added-files-list` is a separate input so older release
files modified by the PR are not incorrectly treated as new content.

**2. Add to `scanArgs` before invoking npx:**

```bash
scanArgs+=(--added-files-list "$addedFilesPath")
```

**3. After the changed-hunk loop, add a line-1 anchor for added/renamed files:**

```bash
while IFS= read -r file || [[ -n "$file" ]]; do
    if [[ -n "$file" && -s "$(Build.SourcesDirectory)/$file" ]]; then
        printf '%s\t1\t1\n' "$file" >> "$changedLinesPath"
    fi
done < "$addedFilesPath"
```

This keeps the TSV format of the supplied Bash task. A pure rename can have no changed-line hunks;
without this anchor, a folder-version finding can fail the gate yet be omitted by the PR comment
step's changed-line filter. Existing overlapping ranges for added files are harmless.

**4. Fix the findings counter's zero-result case under `set -euo pipefail`:**

```bash
findingsCount="$(grep -c '^[[:space:]]*"RelativePath"[[:space:]]*:' "$findingsPath" || true)"
echo "Findings count: $findingsCount"
```

The original `grep -o ... | wc -l` returns nonzero when no finding matches. That can fail an otherwise
successful clean scan before output variables are exposed. The revised counter tolerates zero
findings while preserving the reviewer's exit code and JSON output.
