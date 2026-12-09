# Analyzer output contract v1

Each JSON report identifies the producer and states whether the analysis completed.
See the [JSON Schema](analyzer-output-v1.schema.json) for the envelope and payloads.
Coordinates are one-based and paths are relative to the repository when available.

| Field | Meaning |
| --- | --- |
| `schemaVersion` | Integer `1`. A consumer rejects versions it cannot interpret. |
| `tool` | `cmf-codereview` or `ai-code-review`. |
| `status` | `complete`, `partial`, or `failed`. Partial and failed runs can report findings. A failed or partial run cannot resolve previous findings by absence. |
| `warnings` | Optional machine-readable warning codes. A non-empty array indicates incomplete coverage. |
| `findings` | The scanner's existing `Finding` objects. Required for `cmf-codereview`. |
| `comments` | The reviewer's existing comment objects. Required for `ai-code-review`. |
| `coverage` | Optional Azure PR iteration and changed, reviewable, submitted and reviewed file counts. |

The orchestrator accepts the official scanner's JSON array, its enriched
`Findings` report, and previously generated v1 envelopes. With v1 it uses the
structured status and warning codes. For the official scanner it interprets the
existing stderr warnings. A repository with no eligible CMF folders has partial
static coverage, which leaves AI review available and protects earlier findings
from automatic resolution by absence.

The managed Azure adapter emits v1 with the existing `comments`, `complete` and
`coverage` fields. `complete` agrees with `status`. A truncated diff carries
`truncated-diff`. A provider failure in one or more review bundles carries
`bundle-execution-failed` and a failed status. Findings and verified coverage
from successful bundles are retained. The orchestrator still accepts the
vendor JSON with progress messages, including local reviews and custom commands,
and the legacy top-level or nested `review.comments` import. The managed adapters
optionally add `roslynId` and `roslynKind` to a comment after checking that its
reference was offered for the same file and line in the model's bundle. The
orchestrator validates these fields against the exact C# expression, issue kind
and static finding before using the reference.

New Azure reports include `excludedFiles`, `filesWithoutAdditions` and
`reviewedPaths`. The run can be complete when all changes are accounted for by
reviewed files, explicit exclusions or files with no reviewable additions.
Only files verified in `reviewedPaths` can resolve an absent AI finding on a
surviving file. A file deletion can resolve its previous findings when Git
confirms the deletion and all originating analyzers finished. A rename keeps
the previous discussion.

### Query deduplication

The analyzer can derive the relationship between creation and execution of an
unambiguous local query in the same loop from C# source. It also accepts
`QueryCreation` (`Line` and `CodeAnchor`) from earlier versions of the scanner.
A repeated-execution AI finding can refer to either location. An allocation
complaint alone, an ambiguous relationship and unrelated loads stay separate.
SARIF records the primary location and each origin's original line. A merged
query can be discussed on its changed creation line when the execution is outside
the PR diff.
