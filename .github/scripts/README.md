# PR metadata checks

**Check PR metadata** reports advisory warnings in the GitHub Actions run summary for open, non-draft pull requests. It runs when a PR opens, reopens, becomes ready for review, or receives new commits. After editing a description, linked Issue, milestone, or reviewer assignment, use **Re-run jobs** on the existing run to check the latest metadata without pushing a commit.

The workflow runs the checker from the default branch and reports warnings as Actions annotations. The run summary groups checks under **Description**, **Metadata**, and **PR stack rules**. Warnings explain what to fix under the relevant check. Checks that do not apply are marked ➖. For PRs from branches within this repository, the workflow posts and maintains one comment with those results, including when there are no warnings. Fork and Dependabot runs use the Actions summary and annotations. Metadata warnings do not fail the job. An API error fails the job so it cannot appear to have completed the check.

## Pull requests

Include a summary and how you verified the change. Link the Issue in the PR's **Development** section. Plain Issue numbers or URLs in the title or description do not satisfy the association check. For example:

```markdown
## Summary
Explain the change and its scope.

## Validation
Describe the tests or manual checks you performed.

Stack parent: PR #122
```

Link the preceding PR when the target branch is the source of another open PR. The check uses **Stack parent** when that field is present and accepts a link elsewhere in the description if the field is omitted. Use `Closes #123` when the PR completes Issue #123 and targets the default branch.

Request a review from a person or team. A submitted review from someone other than the author also satisfies the check. Set a release milestone on the PR, even if its linked Issues already have one. Milestones in the same repository are compared by number. Across repositories, the check compares their titles. If the PR and Issues have different milestones, explain the exception with `Release: cross-release — <reason>`.

Use `Issue: N/A — <reason>` only for occasional changes that have no associated Issue.

## Linked Issues

Include context, a result that a reviewer can verify, and a release milestone when applicable. Use **Acceptance criteria** for implementation Issues, or native sub-issues or a **Work items** checklist with Issue references for aggregators. For bugs, include **Steps to reproduce**, **Observed result**, and **Expected result**. Use `Release: N/A — <reason>` when a milestone does not apply or is still undecided.

The check inspects up to 20 unique Issues linked in Development and makes up to 20 additional child Issue lookups. The summary warns if a limit is reached.

Run the local tests with `node --test .github/scripts/check-pr-metadata.test.mjs`.

For a live smoke test, open a non-draft PR and inspect the **PR metadata** section in the Actions run summary.
