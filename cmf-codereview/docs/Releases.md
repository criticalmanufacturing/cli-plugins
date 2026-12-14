# Build a package for manual testing

The `Package-CodeReview` GitHub Actions workflow builds and validates an npm package on pull requests to `main` that change `cmf-codereview/`, the root `NuGet.Config` or `.gitattributes`, the package workflow, or the shared publication workflow. It also runs on every push to `main`. To run it manually, use **Actions > Package-CodeReview > Run workflow**.

## Choose the next version

Edit `version` in **`cmf-codereview/npm/package.json`** when preparing a release. Use an exact npm version without a `v` prefix, such as `2.4.7` or `7.0.0-rc.2`. The workflow supports stable and prerelease versions and has no fixed target version. The automation change itself does not bump the distributed package version; prepare the next release version separately after merging it.

This manifest is the workflow's source for the package version. The workflow reads it and sets the same version in `src/cmf-codereview.csproj` before building, so the executable and npm package agree. There is no workflow version input, automatic version bump, source commit, Git tag or GitHub release. The root `cmf-codereview/package.json` belongs to the build tooling and does not set the distributed plugin's version.

Multiple runs can build the same version while it is being tested. Each artifact belongs to its own workflow run; `manifest.json` records the exact source commit and SHA-512 integrity. Use those values to distinguish builds of the same version. For a PR run, the commit is the GitHub checkout commit, normally the PR test merge commit.

## What must pass

1. Package helper tests validate version handling, executable stamping, archive contents and integrity checks.
2. The .NET solution is restored, built in Release configuration and tested.
3. Self-contained Windows x64, Linux x64 and Intel macOS x64 executables are bundled into one npm `.tgz`.
4. The archive is checked for all three executables, and its version, source commit and SHA-512 integrity are saved in `manifest.json`.
5. Separate native jobs on Windows, Linux and Intel macOS install that exact archive, check the executable version and scan a small fixture containing an expected `LoadInsideLoop` finding.
6. Only after all those jobs pass does **Package ready for manual testing** verify the archive again and upload the final **`codereview-<version>`** artifact.

No approval, publishing environment, registry credential or release switch is needed. Normal NuGet restore and public npm dependency access must be available to the runners; the dry run also needs access to the configured registry. The workflow does not publish to RepoFlow, change `next`/`latest`, or run a consuming project's integration pipeline.

## Dry run before merging

1. Push the branch and open or update a pull request to `main`. Relevant changes trigger `Package-CodeReview`; alternatively, run **Actions > Package-CodeReview > Run workflow** and select the branch.
2. Wait for packaging and the platform smoke tests. The `dry-run` job then verifies the resulting archive and runs `npm publish --dry-run --tag=next` without uploading it or using an npm publish token.
3. Open the `dry-run` job logs and confirm that **Dry run publication of the verified tarball** succeeds. A dry run does not prove that the publish token has access or that the registry accepts the upload.

## Download and test

1. Open the PR's **Package-CodeReview** check or select the run under **Actions > Package-CodeReview**.
2. Confirm the workflow completed successfully, including `validate` and **Package ready for manual testing**.
3. Download **`codereview-<version>`** from the run's **Artifacts** section, where `<version>` is the value in `npm/package.json` for that run. Extract the downloaded ZIP to obtain the `.tgz`, `manifest.json` and `pack.json`.
4. Install the extracted `.tgz` in your manual test environment. For example, from a temporary npm project:

   ```bash
   npm install /path/to/criticalmanufacturing-codereview-<version>.tgz
   npx --no-install cmf-codereview --version
   npx --no-install cmf-codereview scan --repository-root /path/to/customization --output findings.json
   ```

   Replace `<version>` with the version in the downloaded archive's filename before running these commands.

5. Test the package in a consuming project's PR validation pipeline, including dependency restoration and inline PR comments. Use the same archive and keep the source commit/integrity with your test results.

The final artifact is kept for 30 days. An **`unvalidated-codereview-<version>`** artifact is used to transfer the archive between jobs and is kept for one day. It can exist even if a platform test fails; it is not ready for manual testing. If the workflow fails, fix the failure and use the final artifact from a successful run.

## Publish a tested package

1. Configure the `CODEREVIEW_NPM_TOKEN` repository secret with publish access to the Collaboration Hub dev npm registry.
2. Select a successful `Package-CodeReview` run from a push to `main` or a manual run on `main`. Complete integration testing with that run's `codereview-<version>` artifact.
3. Open **Actions > Publish-CodeReview > Run workflow**, select `main`, enter the package run ID shown in its URL, and clear **Validate without publishing**. The workflow publishes with the `next` tag.

`Publish-CodeReview` defaults to a dry run. A manual dry run may use a successful package run from the selected branch; actual publication requires `main`. Both modes verify the archive version, source commit, and SHA-512. The registry's upload limit still applies to actual publication. Use a new version once a version has been published.
