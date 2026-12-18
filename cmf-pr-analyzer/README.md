# cmf-pr-analyzer

The CMF pull request analyzer combines the official static scanner with optional
AI review and writes HTML, Markdown and SARIF reports. The
[repository overview](../README.md) lists the available CLI plugins.

## Local setup for developers

Open your project in its Dev Container and run these steps from a terminal inside
the container. Use an x64 container with Git, Node.js 22 or later, npm, and access
to the CMF npm feed. The npm packages include the .NET executables. To run
`dotnet restore` for entity-aware static rules, use the .NET SDK configured
by your project.

### 1. Install the analyzer

Install the analyzer in a private npm prefix. npm installs the official
`@criticalmanufacturing/codereview@1.2.0` dependency with it. The command
directory exposes only `cmf-pr-analyzer`, so your existing `cmf codereview`
command keeps using its own installation.

```sh
export CMF_REVIEW_NPM_REGISTRY=https://dev.criticalmanufacturing.io/repository/npm-public/
install_dir="${XDG_DATA_HOME:-$HOME/.local/share}/cmf-pr-analyzer"

npm install --global --prefix "$install_dir/npm" \
  --registry "$CMF_REVIEW_NPM_REGISTRY" \
  "--@criticalmanufacturing:registry=$CMF_REVIEW_NPM_REGISTRY" \
  @criticalmanufacturing/pr-analyzer@1.1.0
mkdir -p "$install_dir/commands"
ln -sfn ../npm/bin/cmf-pr-analyzer "$install_dir/commands/cmf-pr-analyzer"
export PATH="$install_dir/commands:$PATH"
cmf-pr-analyzer --version
```

If you receive the release archives directly, replace the `npm install` command
above with the command below and run the same remaining steps. Extract the
original scanner `.tgz` from the [official release ZIP](https://github.com/criticalmanufacturing/cli-plugins/releases/tag/cmf-codereview/1.2.0).

```sh
npm install --global --prefix "$install_dir/npm" \
  ./criticalmanufacturing-codereview-1.2.0.tgz ./criticalmanufacturing-pr-analyzer-1.1.0.tgz
```

Use the same approved version when updating the package or release archive. For future Bash terminals,
add the `install_dir` and `PATH` lines to `~/.bashrc`. For Zsh, use `~/.zshrc`. If your team
uses a different CMF feed, make the `CMF_REVIEW_NPM_REGISTRY` export available
in those terminals too.

### 2. Run a local review

From the checkout you want to review, inspect your changes and open the menu:

```sh
git status --short
cmf-pr-analyzer
```

| Menu option | What it reviews |
| --- | --- |
| **1. Static analysis** | CMF Roslyn rules on changed C# files. The scanner can use the entire checkout for context and can report findings on any line of a changed file. |
| **2. AI review** | Eligible changes in the local Git diff, using the prompt, model and criteria from the central CMF policy. |
| **3. Both** | Runs both reviews and combines matching findings in one report. |
| **4. Static analysis (all discovered files)** | Reviews all C# files discovered by the official scanner, including files outside the current Git diff. |

The default local scope includes staged and unstaged changes relative to `HEAD`
and untracked files that Git does not ignore. A clean checkout has no working-tree
changes to review. The [command-line options](#command-line-usage) cover explicit
comparison bases and other scopes.

For entity-aware static rules, run the usual NuGet restore for your CMF project
before reviewing. If the project uses the CMF NuGet sign-in, run
`cmf login NuGet sync` before `dotnet restore`. The report shows **Partial**
coverage when the scanner cannot load the entity types or find supported CMF
source folders.

For a static review without the menu, run:

```sh
cmf-pr-analyzer analyze --run-roslyn
```

To also include files changed in local commits, fetch the PR target branch and
pass its ref to static analysis. Replace `development` with your target branch.

```sh
git fetch origin
cmf-pr-analyzer analyze --run-roslyn --diff-base origin/development
```

The comparison starts at the merge base with the target branch. Local AI review
uses the working tree compared with `HEAD`, including eligible untracked files.
Use a [PR dry-run](#azure-devops-comment) for AI review of commits already in a PR.

### 3. Enable AI when you need it

AI review needs Python 3.10+ with `venv` and `ensurepip`, access to the Python
package index, and a Bedrock API key provisioned for CMF review. The installed
analyzer fetches `@criticalmanufacturing/pr-review-policy@latest` from the configured CMF feed.
The central policy package supplies the model, prompt and review criteria.

Choose **AI review** or **Both** and enter the Bedrock API key at the hidden
terminal prompt. The container can also inject `AWS_BEARER_TOKEN_BEDROCK` or
mount a credential file outside the checkout.
For a mounted file, set the path as seen from inside the container:

```sh
export CMF_PR_ANALYZER_BEDROCK_TOKEN_FILE=/run/secrets/cmf-bedrock-token
```

The first AI run installs the pinned Python reviewer in a private environment
and can take a few minutes. Later runs reuse that environment. To prepare it in
advance and confirm which policy the tool will use, run:

```sh
cmf-pr-analyzer prepare-ai
cmf-pr-analyzer policy-info
```

`prepare-ai` installs or checks the cached reviewer. `policy-info` fetches the
current policy and displays its version, model, region and prompt hash. Both
commands run without an inference request to Bedrock. With the credential
available through the environment or a mounted file, you can run both analyzers
directly:

```sh
cmf-pr-analyzer analyze --run-roslyn --run-ai --ai-local
```

### 4. Read the results

Start with `.cmf-pr-analyzer/results.html` in a browser. Use
`.cmf-pr-analyzer/results.md` for the text summary and
`.cmf-pr-analyzer/results.sarif` in a SARIF-compatible viewer. The terminal prints
the report paths and the status of each analyzer. Findings are advisory in the
local menu, and a report can contain useful results even when coverage is partial.
When the local static scanner returns valid JSON, the analyzer also saves the
original output to `.cmf-pr-analyzer/results.roslyn.json` next to the SARIF. The
bundled official scanner includes Action Group summaries in that file. Use the
same scanner release to render the detailed report inside the Dev Container:

```sh
scanner="$install_dir/npm/lib/node_modules/@criticalmanufacturing/codereview/dist/linux-x64/cmf-codereview"
"$scanner" report --findings-path .cmf-pr-analyzer/results.roslyn.json \
  --repository-root . --report-format Html --report-path .cmf-pr-analyzer/results.roslyn.html
```

The default report paths are excluded from Git in that checkout.

### Troubleshooting

| Symptom | Check |
| --- | --- |
| npm returns `401`, `403` or `404` | Confirm feed access and that it serves the required versions, or install the original release archives together. For AI, the configured CMF feed must serve the central policy under the `latest` tag. |
| npm requires approval of install scripts | Add `--allow-scripts=@criticalmanufacturing/pr-analyzer,@criticalmanufacturing/codereview` to the npm install command for registry installs when your npm version enforces a script allowlist. For local archives, use their absolute `file:` paths in the allowlist. |
| `cmf-pr-analyzer` is missing in a new terminal | Confirm that the analyzer's `commands` directory is on that terminal’s `PATH`. |
| The AI reviewer cannot create its environment | Run `python3 -c 'import ensurepip, venv'`. On Debian or Ubuntu, install `python3-venv` in the Dev Container image, or run `sudo apt-get update && sudo apt-get install -y python3-venv` inside the container if you have sudo access. |
| Git rejects a trusted bind-mounted checkout because of ownership | From the root of that checkout, run `git config --global --add safe.directory "$PWD"` inside the container. |
| The policy or Bedrock call fails | Use `cmf-pr-analyzer policy-info` to check the policy feed. If that works, check the Bedrock credential and access to the model and region shown by the command. Static analysis can still run. |

## Install the published package on a host

Use Node.js 22 or later, npm and Git on Windows, Linux or macOS x64. On Windows,
install the original archives from PowerShell as follows, or use the package
name and approved version when your feed serves both packages.

```powershell
$install = Join-Path $env:LOCALAPPDATA 'cmf-pr-analyzer\npm'
npm.cmd install --global --prefix $install --ignore-scripts .\criticalmanufacturing-codereview-1.2.0.tgz `
  .\criticalmanufacturing-pr-analyzer-1.1.0.tgz
& (Join-Path $install 'cmf-pr-analyzer.cmd') --version
```

Use `npm` and `cmf-pr-analyzer` on Linux or macOS. On Windows, the `.cmd`
commands also work in PowerShell sessions with a restricted script policy.
If npm returns `401` or `403`, configure your CMF npm feed credentials
and check read access before installing.

For shorter PowerShell invocations, define a function that exposes just the
analyzer from its private prefix:

```powershell
function cmf-pr-analyzer {
    & (Join-Path $env:LOCALAPPDATA 'cmf-pr-analyzer\npm\cmf-pr-analyzer.cmd') @args
}
```

## Install from source

For plugin development, run this from the root of `cli-plugins`:

```powershell
npm.cmd --prefix cmf-pr-analyzer run install:local -- --scanner-package C:\path\to\criticalmanufacturing-codereview-1.2.0.tgz
```

Use `npm` on Linux or macOS. This route needs the .NET 8 SDK and access to the
configured NuGet sources. It builds the PR Analyzer for the current x64 platform
and installs the scanner from the supplied official archive. If npm can resolve
the official scanner from your feed, omit `--scanner-package`. The installer
uses a private npm prefix and prints the directory containing only the analyzer
command. Put that directory on `PATH` before opening the target Git checkout.
Pass `--prefix <directory>` after the `--` separator to choose a different
installation directory.

The target repository does not need to contain either analyzer source tree. Running `dotnet restore` in the
target repository is recommended because entity-aware Roslyn rules use its `obj/project.assets.json` files;
a full target-repository build is not required by the scanner.

## Command-line usage

Call the same analysis directly from a script. For AI runs, provide the
Bedrock credential through the environment or a mounted file as described in
[Enable AI](#3-enable-ai-when-you-need-it).

```sh
cmf-pr-analyzer analyze --run-roslyn
cmf-pr-analyzer analyze --run-ai --ai-local
cmf-pr-analyzer analyze --run-roslyn --run-ai --ai-local
```

Roslyn is diff-scoped by default. For local static scans, the orchestrator combines
working-tree changes (`git diff HEAD`), untracked non-ignored files, and the branch
diff when a base is available. The base is selected from
`--diff-base`, `CMF_PR_ANALYZER_DIFF_BASE`, or `SYSTEM_PULLREQUEST_TARGETBRANCH`, in that order.
An unresolved base or missing common history fails the command. The orchestrator passes a temporary
file list to `cmf-codereview` and removes it when analysis finishes. The
scanner still reads the full repository to build call-graph and loop context, but only findings on changed
files are returned. Use `--changed-files-list` for an explicit list or `--all-files` to opt into a full scan.

| Exit code | Meaning |
| --- | --- |
| `0` | Analysis ran. Findings are advisory and coverage can be partial. |
| `1` | A finding reached an explicitly configured `--fail-on` threshold. With the official policy, only Roslyn findings count toward the threshold. |
| `2` | A command or analyzer failed, for example because AI configuration was missing. An informational PR job should surface this as a warning. |

Findings from successful analyzers remain in the reports if another analyzer
fails. Markdown and HTML show an analyzer-status section, and SARIF uses invocation
notifications for incomplete or failed runs. PR comment resolution still requires
complete coverage.

Validate the setup before reviewing a real PR with a fixture run from the
`cmf-pr-analyzer` source directory. The fixtures live in the source checkout.

```sh
cmf-pr-analyzer analyze \
  --repository-root . \
  --roslyn-findings fixtures/roslyn.json \
  --ai-review fixtures/ai-review.json \
  --output /tmp/cmf-pr-analysis.sarif \
  --summary-output /tmp/cmf-pr-analysis.md
```

With Azure DevOps configured, run both analyzers on a specific pull request:

```sh
cmf-pr-analyzer analyze --run-roslyn --run-ai --pr-id 42
```

In dry-run mode, the managed reviewer reads all pages of the selected Azure DevOps
iteration, comparing file content from its source commit with its common commit.
Use a checkout at the PR source or merge commit when running Roslyn as well.
The default PR scan selects files changed between the pinned common and source
commits. A merge checkout with different tracked content or an unverified scope
override can report findings and keeps previous Roslyn discussions open.
The Markdown summary and SARIF invocation record the iteration and counts of
changed, submitted and successfully reviewed files. The adapter preserves
unified diff context lines during prompt formatting so it can verify the exact
added lines the model received. Verified exclusions and deletion-only files are counted
separately. Missing content and incomplete model responses keep coverage partial.

When both analyzers run under the central policy, Roslyn runs first. The managed
reviewer adds a bounded set of Roslyn hints to a bundle only when the file, changed
line and line text match the scan or a verified query creation site. Each hint
includes structured metadata such as the rule, original severity and enclosing
method. Opus can use an offered finding ID in its existing reference field when
it independently identifies the same operation and issue. The adapter only accepts
references offered in that bundle. The analyzer verifies the quoted C# expression,
issue kind and location before merging. Distinct or ambiguous findings remain
visible. Imported Roslyn results still participate in the final merge.

The installed central policy excludes `Libs/`, `MasterData/`, `MasterDatas/`,
`ExportedObjects/`, and the lockfiles `package-lock.json`, `npm-shrinkwrap.json`,
`yarn.lock` and `pnpm-lock.yaml` from AI review. Binary archives such as `.tgz`
are skipped automatically. Package manifests such as `package.json` remain in scope
because they can carry changes to dependencies, scripts and configuration.

The managed PR and local reviewers mask recognised credential literals in the
diff and context before calling Bedrock. A credential detected on an added line
produces a `secret-redacted` finding with the file and line. The report does not
include its value. Detection covers common password and token assignments,
recognisable token formats, and PEM private keys.

### Repository AI exclusions

Starting with 1.1.0, teams can commit an optional **`.cmf-pr-analyzer.json`**
at the Git root. Keep it alongside the project files, outside the ignored
`.cmf-pr-analyzer/` reports directory. For example:

```json
{
  "version": 1,
  "ai": {
    "exclude": [
      ".agents/skills/",
      "Documentation/generated/",
      "Tests/Release/",
      "Data/fixtures/large-snapshot.json"
    ]
  }
}
```

These rules add to central exclusions for the managed reviewer. Roslyn, model,
prompt, credentials, publication settings and failure thresholds remain unchanged.
Without the file the analyzer uses the existing defaults. To migrate a previous
`excluded_paths` list, copy only the relevant literal paths into `ai.exclude`.
Review single-component directory rules carefully before copying a root prefix.

| Rule | Matches | Still eligible |
| --- | --- | --- |
| `Generated/` | `Generated/a.cs`, `src/Generated/a.cs` | `GeneratedExtra/a.cs` |
| `fixture.json` | `fixture.json`, `tests/fixture.json` | `fixture.json.md` |
| `docs/generated/` | `Docs/Generated/a.md` | `app/docs/generated/a.md` |
| `ui/fixture.json` | `UI/fixture.json` | `app/ui/fixture.json` |

Use UTF-8 JSON with the keys shown above, up to 256 entries and 16 KiB
for both the file and the serialized path list. Matching ignores case and
normalizes backslashes. Add a trailing slash for directories. Absolute paths,
`.` and `..` segments, glob patterns, negation, links and extra settings are
unsupported. For detected renames both names must be eligible. An excluded
file skips the managed diff checks, including credential and launcher checks.
Keep independent security checks enabled.

**Local reviews** use the working-tree file under `--repository-root` (defaults
to the current directory). Run from the Git root. **Azure PR dry-runs and
published reviews** read the file through the Git Items API at the pinned
target commit, even for merge checkouts. A PR changing its own rules therefore
uses the previously approved scope. Grant the existing build identity repository
read access. Malformed rules and unverified reads stop AI review and produce
an error. A requested Roslyn run still proceeds. Reports identify an applied
file by source, rule count and SHA-256. Excluding a path does not resolve an
existing AI finding on that file.

#### Preview a proposed rule change

Use the installed npm package, Python and access to the policy feed. The
preview uses the working-tree configuration and the same path matcher. It
needs no Bedrock key and never calls the model or publishes comments.

```sh
cmf-pr-analyzer preview-ai-scope
cmf-pr-analyzer preview-ai-scope --diff-base origin/main
git diff --name-only --no-renames --diff-filter=d BASE SOURCE > /tmp/paths.txt
cmf-pr-analyzer preview-ai-scope --changed-files-list /tmp/paths.txt
```

Replace `BASE` and `SOURCE` with the common and source commits of a historical
PR. Explicit lists contain one repository-relative path per line and take
precedence over Git discovery. The JSON output labels each path `central`,
`binary`, `project` or `candidate`. A candidate may have no added lines.
The preview evaluates individual names before content checks and rename pairing.
To restore the central defaults, remove the file or set `ai.exclude` to `[]`.

For a local review or PR dry-run, repeat `--ai-exclude` to add diagnostic exclusions:

```sh
cmf-pr-analyzer analyze --run-ai --ai-local \
  --ai-exclude frontend/generated/ --ai-exclude test-fixtures/
```

The same options work with `--pr-id` for Azure PR dry-runs. Published reviews
reject ad hoc CLI exclusions. Upgrade the pinned analyzer package in existing
jobs to enable repository rules. No additional job arguments are required.

The managed reviewer keeps up to six changed files in a bundle and checks the
estimated input tokens, including the rendered prompt and context, before sending
to Bedrock. Azure PR requests are also limited to 512 KiB of serialized input.
The planner preserves post-image line numbers when it splits a file. If an Azure
bundle exceeds a limit or times out, the reviewer can split that bundle again.
Transient provider failures are retried independently and results from completed
bundles are retained. The token estimate includes headroom for the provider tokenizer.

To resume a review, choose a private cache directory outside the checkout and
rerun the same command:

```sh
cmf-pr-analyzer analyze --run-ai --pr-id 42 --official-policy \
  --ai-bundle-cache "$HOME/.cache/cmf-pr-analyzer/pr-42"
```

The cache saves valid responses as bundles finish. The next run sends only failed,
incomplete or previously unattempted bundles. A changed PR iteration, commit,
policy, model or request uses a different cache key. Temporary prompt paths do
not affect cache reuse. The report combines recovered
findings and coverage with the new results. Keep the directory private because
cached responses can contain excerpts of the reviewed code. The cache option is
for dry-runs.

This writes `.cmf-pr-analyzer/results.sarif`, `.cmf-pr-analyzer/results.md` and
`.cmf-pr-analyzer/results.html` and excludes
the default work directory using Git's local exclude file. CI can choose its own
output paths. For an explicit invocation:

```sh
cmf-pr-analyzer analyze \
  --repository-root . \
  --run-roslyn \
  --run-ai \
  --pr-id 42 \
  --output /tmp/cmf-pr-analysis.sarif \
  --summary-output /tmp/cmf-pr-analysis.md \
  --fail-on Error
```
## Architecture

The executable owns orchestration, normalization, deduplication, and SARIF output. An analyzer plugin owns one analysis technology and returns an `AnalyzerRun` with its findings, status and coverage details through `IAnalyzerPlugin`.

AI review comments from `review.comments` (or the top-level `comments` array)
are normalized into the same diagnostics as Roslyn findings. Their file,
line, type, comment, suggestion, and stable fingerprint are preserved in the
SARIF result; comments without a valid line remain SARIF results without a
location.

Cross-tool deduplication requires an unambiguous match for the same C# operation
and issue. Supported matches include load, save, resolve, query execution and
orchestration calls inside loops, direct CM entity construction, loads used only
to read a foreign key, and excessive relation load depth. For a query,
the analyzer can link the creation and execution of the same local in the same
loop. The [versioned output contract](docs/analyzer-output-v1.md) also accepts
that relationship from earlier scanners. A merged result uses
the highest severity, lists both sources in the summary, and retains each source's original
message and suggestion in the SARIF result's `properties.origins`.

Current plugins:

- `cmf-codereview`: CM Framework Roslyn/static analysis.
- `ai-code-review`: the Python AI review CLI, using local Git changes or a pull request in dry-run mode.

Plugins run out-of-process so each tool can keep its own runtime and release
cycle. See the [architecture guide](docs/architecture.md#adding-a-plugin) for how
to register another analyzer and report its coverage.

## Source and custom integrations

The AI adapter expects the JSON review emitted by `code-review-ai-cli` 2.5.0, including when
progress messages surround it. For source-based runs, install that version in the environment providing the `ai-review` command.
A truncation warning is included in the report when the CLI limits the diff.


The official installed CLI accepts `AWS_BEARER_TOKEN_BEDROCK`, `CMF_PR_ANALYZER_BEDROCK_TOKEN_FILE`
or `--bedrock-token-file` for
noninteractive reviews. It rejects `--ai-config` when running the official AI analyzer and
does not discover project-local model or prompt files. Optional PR comment publishing is handled
separately by the orchestrator. Source-based integrations using the unmanaged reviewer still
support `--ai-config` and `cmf-pr-analyzer init`.

```sh
dotnet run --project src/cmf-pr-analyzer.csproj -- analyze \
  --repository-root /workspace/customization \
  --ai-review /tmp/ai-review.json \
  --output /tmp/results.sarif
```

To run the tools directly:

```sh
dotnet run --project src/cmf-pr-analyzer.csproj -- analyze \
  --repository-root /workspace/customization \
  --run-roslyn \
  --roslyn-project /workspaces/cli-plugins/cmf-codereview/src/cmf-codereview.csproj \
  --changed-files-list /tmp/changed-files.txt \
  --run-ai \
  --pr-id 42 \
  --summary-output /tmp/results.md \
  --output /tmp/results.sarif
```

The npm installation uses the scanner bundled in its official dependency. A
source-based run uses the `cmf-codereview` command on `PATH` by default. To use
`--roslyn-project`, build the scanner project in Release mode first. The
orchestrator calls it through `dotnet run --no-build` and reads its JSON output.

The terminal shows analyzer coverage, severity totals and a short list of priorities.
The Markdown summary uses the same priorities for PR comments and Azure build summaries.
Open the standalone HTML report to search by file, rule or finding text and combine filters for severity and source.
Merged findings appear once and retain each analyzer's evidence in the expandable details.
The Critical Manufacturing mark is bundled with the report, and search and filters run offline.
SARIF carries the machine-readable findings, fingerprints, analyzer origins and coverage
status. Use it when another tool needs to consume or compare review results.

Markdown mode (the default) writes both a short summary and an HTML report using the same basename.
Use `--summary-format Html` and an explicit `--summary-output` to write just the HTML report alongside SARIF:

```sh
dotnet run --project src/cmf-pr-analyzer.csproj -- analyze \
  --repository-root /workspace/customization \
  --roslyn-findings /tmp/roslyn.json \
  --ai-review /tmp/ai-review.json \
  --summary-output /tmp/results.html \
  --summary-format Html \
  --output /tmp/results.sarif
```

To fail the command when findings reach a level, use `--fail-on Error`, `Warning`, or `Note`. The SARIF and summary are written before the non-zero exit code is returned:

```sh
... --fail-on Error
```

### Azure DevOps comment

Comment publishing is explicit. It maintains one short summary of findings on verified changed lines,
with a link to the build artifacts when run in Azure Pipelines. The full Markdown, HTML and SARIF
reports still include findings outside those lines. New inline discussions require a verified location
on the reviewed PR diff. To update or reopen an existing discussion, the finding and the tracked
thread position must both be in scope. Only threads belonging to the authenticated publishing
identity are updated. Use a single publishing identity for a pipeline.

Publishing requires a checkout of the current PR source or merge commit with clean tracked files.
Fetch enough Git history to include the common commit. The publisher checks the PR revision before
writing and before resolving threads. Missing findings are marked fixed only when the tracked thread
position is still in the verified PR diff and all recorded analyzers completed with sufficient coverage.
Discussions whose position is outside the diff or could not be verified stay open.
The publisher can close a discussion without replies when Git confirms that its file was deleted.
For threads with an AI origin, the publisher compares the PR source with the commit where
it last matched the finding. It requires a substantive edit at the observed location.
Retries, commits in other files, and edits elsewhere in the same file keep the discussion
open when the model omits the finding. If the previous commit or the tracked location cannot
be verified, the discussion stays open. Older threads without a recorded source commit
need to match the finding again before a later run can resolve them.

The pipeline updates PR discussions when comment publication is enabled.
Use the local menu or a PR dry-run to generate local reports. The pipeline can
attach reports to linked work items independently of comment publication.
Imported results, restricted Roslyn scopes,
and missing Roslyn entity metadata cannot authorize resolution. The managed reviewer checks that
Bedrock received the added lines from the verified PR revision and completed each response with
valid structured findings. Excluded files, diffs without reviewable additions, incomplete responses,
and providers without verifiable coverage still allow reporting, with affected discussions kept open.
A custom AI command can signal verified coverage in its structured report with top-level `"complete": true`.
The publisher reconciles exact duplicates it encounters. Azure DevOps does not expose a conditional
thread create, so overlapping runs can briefly create multiple threads before reconciliation. The token is read from `AZURE_DEVOPS_TOKEN` or from `--azure-devops-token-file`; it is never included in command arguments or output.

For a local PR dry-run, set `AZURE_DEVOPS_URL`, `AZURE_DEVOPS_PROJECT` and
`AZURE_DEVOPS_REPOSITORY`. Read the PAT from a file outside the checkout:

```sh
cmf-pr-analyzer analyze --run-roslyn --run-ai --pr-id 42 \
  --azure-devops-token-file "$HOME/.config/cmf/azure-devops-pat"
```

## Azure Pipelines integration

The `cmf-dev` CLI owns pipeline scaffolding. The analyzer runs as a step in
the project's existing Azure DevOps PR validation job. The job installs the
approved analyzer version from a feed that serves the pinned static scanner
and the central policy's `latest` release.

The job supplies a clean PR checkout with enough history for the common
commit, restores the project when static rules need entity references, and
maps `System.AccessToken` to `AZURE_DEVOPS_TOKEN` with
`AZURE_DEVOPS_TOKEN_SCHEME=Bearer`. Authorize the Secure File containing the
Bedrock API key and provide its path through `CMF_PR_ANALYZER_BEDROCK_TOKEN_FILE`.
Set `CMF_REVIEW_NPM_REGISTRY` to the CMF feed used for the central policy.
The analyzer logs the actual policy version, model, region and prompt hash.

A reports-only invocation in an existing job is:

```sh
cmf-pr-analyzer analyze --run-roslyn --run-ai --official-policy \
  --pr-id "$SYSTEM_PULLREQUEST_PULLREQUESTID"
```

Add `--publish-comment` to publish a closed summary and open inline
discussions on verified changed lines. Add `--attach-work-items` to attach
HTML and SARIF to PR-linked work items for the reviewed source commit. The
analyzer logs an informational message when the PR has no linked work items.
Grant the job identity the Azure DevOps permissions for the actions you enable.

The job can publish the HTML, Markdown and SARIF files as build artifacts.
Keep findings advisory by leaving `--fail-on` unset. Configure the review step
to surface operational failures as warnings if it is an informational check.

## Build and test

Run these commands from `cmf-pr-analyzer/` in this repository.

```sh
dotnet restore src/cmf-pr-analyzer.csproj
dotnet build src/cmf-pr-analyzer.csproj --configuration Release --no-restore
dotnet test tests/PrAnalyzer.Tests.csproj --configuration Release
node --test tests/fetch-policy.test.cjs
```

In a Python virtual environment with the pinned reviewer and SDK, run the adapter suite:

```sh
python -m pip install 'code-review-ai-cli[bedrock]==2.5.0' 'boto3==1.44.20'
python -m unittest discover -s tests -p test_azure_repos_adapter.py
```

For development in a Dev Container, include the .NET 8 SDK alongside the runtime
prerequisites above. Use `cmf-pr-analyzer prepare-ai` to prepare its Python reviewer.

The GitHub **Test PR Analyzer** workflow runs these suites, builds a Linux x64
archive and installs it alongside the pinned official scanner. The smoke test
checks the packaged MIT license, the CLI version and a scan of a changed C# file.

## Package a release

From `cmf-pr-analyzer/`, build the Windows, Linux, and Intel macOS bundles and
pack them into an npm archive:

```sh
npm install
npm run build:bundle
npm run pack
```

The archive is written to `npm/packs/`. It includes the repository's MIT license.
Install the archive with the official scanner dependency and check
`cmf-pr-analyzer --version` before releasing it. Use a GitHub release tag of the
form `cmf-pr-analyzer/<version>` on the merged source revision and attach the
`.tgz` to the release. The package manifest defines the CMF npm publishing
registry. Use a new version when publishing a change to an already published
archive.
