# Critical Manufacturing CLI plugins

Plugins for the [Critical Manufacturing CLI](https://github.com/criticalmanufacturing/cli).

| Plugin | What it does | Build and validation |
| --- | --- | --- |
| [cmf-codereview](cmf-codereview/README.md) | Static analysis of CM customization C# code. Produces JSON findings and Markdown, HTML, or SARIF reports. Supports static review of Azure DevOps PRs. | [Build from source](#developing-cmf-codereview) · [Package workflow](cmf-codereview/docs/Releases.md) |
| [cmf-audit](cmf-audit/README.md) | Audits CM CLI projects locally or from a project hosted on GitHub. | [Build, test and package](cmf-audit/README.md#1-install-dependencies) |
| [cmf-pr-analyzer](cmf-pr-analyzer/README.md) | Combines the official static scanner with optional AI review, merges matching findings, and generates HTML, Markdown and SARIF. | [Build and test](cmf-pr-analyzer/README.md#build-and-test) · [Package a release](cmf-pr-analyzer/README.md#package-a-release) |

## Pull request analysis

Follow the [Dev Container setup](cmf-pr-analyzer/README.md#local-setup-for-developers)
to install the analyzer from the CMF npm feed. Run `cmf-pr-analyzer` from your
project checkout to select static analysis, AI review, or both. The installed AI
reviewer uses the latest published central policy.

The `cmf-dev` CLI owns pipeline scaffolding. In the existing Azure DevOps PR job,
the analyzer can post on verified changed lines and attach HTML and SARIF to
linked work items. See the [Azure Pipelines guide](cmf-pr-analyzer/README.md#azure-pipelines-integration)
for job inputs, reporting and publication options.

The repository also contains [ADO Telemetry](cmf-ado-telemetry/README.md), a
standalone MES feature providing event definitions, datasets and dashboards.
Its deployment packages are independent of the optional `cmf-audit` collector.

## Repository layout

Each plugin maintains its source, tests, npm package and developer guide in its
own directory. The guides list the prerequisites and commands for each plugin.
The root [NuGet.Config](NuGet.Config) provides the nuget.org source.

## Developing cmf-codereview

For work on the static scanner, use the .NET 8 SDK specified by
[cmf-codereview/global.json](cmf-codereview/global.json). Node.js and npm are
needed to build its npm package.

```sh
cd cmf-codereview
dotnet restore cmf-codereview.sln
dotnet build cmf-codereview.sln --no-restore
dotnet test cmf-codereview.sln --no-build

dotnet run --project src/cmf-codereview.csproj -- review --repository-root /path/to/customization
```

Use the [Package-CodeReview guide](cmf-codereview/docs/Releases.md) for the
versioned archive tested on Windows, Linux and Intel macOS. To build an archive
locally from the same directory, run `npm install`, `npm run build:bundle`
and `npm run pack`. The archive is written to `cmf-codereview/npm/packs/`.
The [scanner builder manifest](cmf-codereview/package.json) defines the scanner's
manual versioning and publishing commands.
