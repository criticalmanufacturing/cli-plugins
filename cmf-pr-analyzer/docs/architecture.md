# Architecture

```mermaid
flowchart LR
    CMF[cmf-dev scaffolding] --> CI
    CI[Azure DevOps PR build] --> OR[cmf-pr-analyzer]
    LOCAL[Local terminal menu or command line] --> OR
    OR --> R[IAnalyzerPlugin]
    OR --> A[IAnalyzerPlugin]
    POLICY[Central policy in the CMF npm feed] --> OR
    R --> ROS[cmf-codereview]
    A --> AI[AI Code Review CLI]
    ROS --> D[Normalized Diagnostic]
    AI --> D
    D --> S[Deterministic SARIF 2.1.0]
    D --> H[Markdown or HTML summary]
    D --> C[Optional Azure DevOps PR publication]
    S --> U[CI build artifacts]
    H --> U
```

## Boundaries

- `Program.cs` registers commands and handles entry through the terminal menu. `AnalyzeCommand` maps CLI options to a `ReviewRequest`. `ReviewRunner` handles policy and revision resolution, reports, and optional publication for both local and CI runs.
- `IAnalyzerPlugin` is the extension point. A plugin owns process/API invocation and returns an `AnalyzerRun` with normalized findings and its execution and coverage status.
- `AnalyzerContext` carries repository inputs and optional Azure DevOps target and revision data for the managed AI reviewer.
- `DiagnosticAggregator` owns normalization, severity mapping, paths, and fingerprints. Cross-tool equivalence uses explicit rule mappings and a one-to-one match on the file, line and C# expression.
- `SarifWriter` writes findings as results and operational status as invocations. `SummaryWriter` includes the same status in the local and PR summaries.
- Azure DevOps publication is explicit and isolated from analyzer plugins. It pins the PR revision, reconciles owned discussions, and resolves missing findings only with complete analyzer coverage. For threads with an AI origin, the publisher uses the last matching source commit and location recorded in the thread to verify that the tracked line was edited. Roslyn uses the pinned common and source commits to select PR files. A scan on a different tracked tree can report findings without resolving previous ones.
- Managed Azure PR reviews also pin the iteration in dry-run mode. The managed reviewer follows the changes API continuation, requests file content by commit and compares the additions in each successful Bedrock request with the pinned diff.
- The installed CLI reads the latest published central policy at the start of each AI review. It resolves the policy outside the project's npm workspace and records the package version and model used in its reports. Static analysis runs independently of the policy feed. The local configuration wizard is available for source-based integrations using an unmanaged reviewer.
- `cmf-dev` owns Azure Pipelines scaffolding. The existing PR job supplies the checkout, job token, service connections, Bedrock Secure File and failure threshold. The analyzer can run locally or in the job with the same policy.

Analyzers run out-of-process. This keeps Python, Roslyn, model SDKs, and future tools independently deployable. It also means the orchestrator must keep process timeouts, cancellation, exit codes, and output parsing explicit.

## Adding a plugin

Implement `IAnalyzerPlugin` and return an `AnalyzerRun` with findings and coverage.
Wire the tool into `ReviewRunner`, which currently assembles the static and AI
stages, and expose its inputs through `ReviewRequest` and `AnalyzeCommand`.
The runner owns report output, comment publication and the command exit code.

## Security

The AI plugin uses local Git mode in the terminal menu and passes `--dry-run` for pull requests. The orchestrator owns the optional publication step. The managed Azure adapter receives the job token through its environment and the Bedrock key comes from an authorized Secure File in CI. The central policy package provides the model and prompt. The managed reviewer redacts recognized secrets from the diff and output. Credentials must never be included in SARIF, logs, fixtures, or command arguments.

The policy trust boundary is the configured CMF feed and its release permissions. Protect the Azure YAML and the service connections that choose and access that feed.
