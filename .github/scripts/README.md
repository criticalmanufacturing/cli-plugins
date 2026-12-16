# PR metadata checks

**Check PR metadata** helps authors complete their GitHub pull requests before review. No local installation is required. It runs automatically when a non-draft PR opens, reopens, becomes ready for review, or receives new commits.

## Find and refresh the results

Open the bot's **PR metadata** comment in the PR's **Conversation** tab. The bot updates the same comment on later runs. You can also open **Checks → Check PR metadata** and follow the link to the Actions run summary. Fork and Dependabot PRs report results in Actions without a bot comment.

- ✅ The rule applies and passed.
- ⚠️ The rule needs attention. The line underneath explains what the checker found and how to fix it. These warnings also appear as Actions annotations and do not fail the job. An unexpected API error fails the job.
- ➖ The rule does not apply to the data available for this PR. For example, bug-specific checks only run for linked Issues identified as bugs.

After changing the PR description, a Development link, an Issue, a milestone, or a reviewer, use **Re-run jobs** on the existing Actions run to check the updated data without pushing a commit.

## What the checker validates

### Description

| Check | How it is evaluated |
| --- | --- |
| PR summary | Looks for a short explanation in the description's opening text or a section such as **Summary**, **Description**, or **What changed**. |
| Validation details | Looks for how the change was checked under a heading such as **Validation**, **Testing**, or **Verification**. Placeholders such as `TODO` and `N/A` do not count as validation. |

For example:

```markdown
## Summary
Report which deployment folders reference missing DEEs.

## Validation
Ran the scanner against the deployment fixture and confirmed it reports each missing reference.
```

### Metadata

| Check | How it is evaluated |
| --- | --- |
| Reviewers | Looks for a review requested from a person or team in **Reviewers**. An approval, change request, or submitted review with comments from someone other than the PR author also counts. |
| PR milestone | Looks for a milestone set on the PR itself, even when the linked Issues already have milestones. |
| Issue linked in Development | Uses the Issues GitHub lists under **Development**. Link the intended Issue there. A plain Issue number or URL in the PR title or description is only a mention. A closing reference such as `Closes #123` counts when GitHub recognises it as a link on a PR targeting the default branch. For occasional work with no associated Issue, add `Issue: N/A — <reason>` to the description. |
| Linked Issue accessible to the workflow | Checks that each official link points to an Issue the workflow can read. |
| Issue context or description | Looks for an explanation of the problem or intended change in the Issue's opening text or a section such as **Description**. |
| Acceptance criteria or tracked child work | Looks for **Acceptance criteria** or tracked child work. Tracked work can be GitHub sub-Issues or a **Work items** checklist containing valid Issue references. |
| Child Issue links in Work items | When the Issue has a **Work items** section, looks for tracked child Issues. |
| Issue milestone | Looks for a milestone on each linked Issue, or a justified `Release: N/A — <reason>` when a milestone does not apply or is still undecided. |
| Bug reproduction steps, observed result, and expected result | Checks all three separately for each Issue identified as a bug by its type, `bug` label, `Bug:` title, or reproduction or observed-result section. Use **Steps to reproduce**, **Observed result**, and **Expected result** in the Issue. |
| Milestone alignment across linked Issues | Compares the milestones of linked Issues when at least two have milestones. |
| Milestone alignment between the PR and linked Issues | Compares the PR's milestone with each linked Issue that has a milestone. The warning names the PR, Issue, and both milestones. |

The two alignment checks compare milestone numbers within the same repository and titles across repositories, ignoring case and surrounding spaces. If the milestones differ, confirm the intended release and update whichever milestone is incorrect. For an intentional difference, use `Release: cross-release — <reason>` in the PR description.

### PR stack rules

| Check | How it is evaluated |
| --- | --- |
| Parent PR reference | If the target branch is the source branch of another open PR, looks for a link to that PR in the description. Put it under `Stack parent: PR #122`, or link it elsewhere if you omit the field. |
| Closing keywords in an intermediate PR | If the PR targets a branch other than the repository's default, looks for references like `Closes #123`, `Fixes #123`, or `Resolves #123` in the title and description. Use a regular reference in intermediate PRs and reserve closing keywords for the PR that completes the Issue on the default branch. |

## Limits and testing

The checker inspects up to 20 unique Issues linked in Development and makes up to 20 additional child Issue lookups. It reports when a limit prevents complete coverage. The workflow loads the checker from the repository's default branch.

To test checker changes locally, run `node --test .github/scripts/check-pr-metadata.test.mjs` from the repository root using Node.js 24. For a live smoke test, open a non-draft PR and inspect the **PR metadata** comment or the Actions run summary.
