import { appendFileSync, readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const repositoryPattern = /^[a-z\d_.-]+\/[a-z\d_.-]+$/i;
const closingKeyword = /\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s*:?\s*$/i;
const referenceLimit = 20;

class CheckError extends Error {}

const aliases = {
  summary: ['summary', 'description', 'context', 'motivation', 'what changed', 'changes', 'problem'],
  validation: ['tests?', 'testing', 'validation(?: after [^:]+)?', 'verification', 'how (?:i|to) test', 'test plan'],
  expected: ['expected(?: behavior| behaviour| result| outcome)?', 'desired outcome', 'goal', 'objective'],
  observed: ['actual(?: behavior| behaviour| result| outcome)?', 'observed(?: behavior| behaviour| result)?'],
  reproduction: ['(?:steps|how) to reproduce', 'reproduction', 'repro'],
  criteria: ['acceptance criteria', 'definition of done'],
  // Keep the plural heading separate from the singular PR Issue field.
  children: ['work items', 'sub[ -]?issues', 'child issues'],
  issue: ['issues?', 'work item'],
  parent: ['stack parent', 'parent pr', 'depends on'],
  release: ['release', 'milestone'],
};
const heading = Object.entries(aliases).map(([key, names]) => [key, new RegExp(
  `^(?:#{1,6}\\s+)?(?:\\*\\*|__)?(?:${names.join('|')})(?:\\*\\*|__)?(?:\\s*:\\s*(?:\\*\\*|__)?(.*))?$`, 'i',
)]);

function cleanMarkdown(value) {
  return String(value ?? '').replace(/<!--[^]*?-->/g, '')
    .replace(/^ {0,3}([`~]{3,})[^\n]*\n[^]*?(?:^ {0,3}\1[ \t]*$|(?![^]))/gm, '')
    .replace(/^\s*>.*$/gm, '');
}

function sections(body) {
  const result = { intro: '' };
  let current = 'intro';
  for (const raw of cleanMarkdown(body).split(/\r?\n/)) {
    const line = raw.trim();
    const section = heading.find(([, pattern]) => pattern.test(line));
    if (section) {
      const [key, pattern] = section;
      current = key;
      result[key] = `${result[key] ?? ''}\n${line.match(pattern)[1] ?? ''}`;
    } else if (/^#{1,6}\s|^\*\*[^*]+\*\*$/.test(line)) {
      current = 'other';
    } else {
      result[current] = `${result[current] ?? ''}\n${line}`;
    }
  }
  return result;
}

function meaningful(value) {
  return String(value ?? '').split('\n').some((raw) => {
    const line = raw.trim().replace(/^[-*+]\s+(?:\[[ xX]\]\s*)?/, '').trim();
    return /[\p{L}\p{N}]/u.test(line) &&
      !/^(?:n\/?a|none|todo|tbd|pending|not tested|not applicable|[-?]+)\.?$/i.test(line) &&
      !/^(?:(?:refs?|relates to|closes?|fixes?|resolves?|pr|issue|parent pr)\s*:?\s*)?#\d+\.?$/i.test(line);
  });
}

function references(text, repository) {
  const found = [];
  const cleaned = cleanMarkdown(text).replace(/`[^`\n]*`/g, '');
  const pattern = /https:\/\/github\.com\/([\w.-]+\/[\w.-]+)\/(issues|pull)\/(\d+)(?![\w/])|(?<![\w/])(?:(\w[\w.-]*\/[\w.-]+))?#(\d+)\b/gi;
  for (const match of cleaned.matchAll(pattern)) {
    const before = cleaned.slice(Math.max(0, match.index - 45), match.index);
    const closing = closingKeyword.test(before);
    const type = match[2]?.toLowerCase() ?? (/\b(?:pr|pull request)\s*:?\s*$/i.test(before) ? 'pull' : undefined);
    const number = Number(match[3] ?? match[5]);
    if (!Number.isSafeInteger(number) || number < 1) continue;
    found.push({ repository: (match[1] ?? match[4] ?? repository).toLowerCase(), number, type, closing });
  }
  return found;
}

const referenceKey = ({ repository, number }) => `${repository}#${number}`;
const hasException = (value, kind) => String(value ?? '').split('\n').some((line) => {
  const [, label, reason] = line.trim().match(/^([a-z/-]+)\s*[-–—:]\s*(.+)$/i) ?? [];
  return label?.toLowerCase() === kind && meaningful(reason);
});

async function request(fetcher, token, endpoint, payload, optional = false) {
  const response = await fetcher(`https://api.github.com${endpoint}`, {
    headers: {
      Authorization: `Bearer ${token}`,
      Accept: 'application/vnd.github+json',
      ...(payload ? { 'Content-Type': 'application/json' } : {}),
    },
    method: payload ? 'POST' : 'GET',
    body: payload ? JSON.stringify(payload) : undefined,
    redirect: 'error',
    signal: AbortSignal.timeout(15_000),
  });
  if (optional && response.status === 404) return null;
  if (!response.ok) throw new CheckError(`GitHub API request failed (HTTP ${response.status}).`);
  return response.json();
}

const linkedIssuesQuery = `query($owner: String!, $name: String!, $number: Int!, $after: String) {
  repository(owner: $owner, name: $name) {
    pullRequest(number: $number) {
      closingIssuesReferences(first: 50, after: $after) {
        nodes { number repository { nameWithOwner } }
        pageInfo { hasNextPage endCursor }
      }
    }
  }
}`;

async function linkedIssues(api, repository, number) {
  const [owner, name] = repository.split('/');
  const linked = new Map();
  let after = null;
  do {
    const result = await api('/graphql', { query: linkedIssuesQuery, variables: { owner, name, number, after } });
    const connection = result.data?.repository?.pullRequest?.closingIssuesReferences;
    if (result.errors?.length || !connection) throw new CheckError('GitHub could not read the PR’s linked Issues.');
    for (const issue of connection.nodes) {
      const reference = { repository: issue.repository.nameWithOwner.toLowerCase(), number: issue.number };
      linked.set(referenceKey(reference), reference);
    }
    after = connection.pageInfo.hasNextPage ? connection.pageInfo.endCursor : null;
  } while (after);
  return [...linked.values()];
}

async function hasTrackedChildren(api, readChildIssue, reference, issue, fields, criteria) {
  const endpoint = `/repos/${reference.repository}/issues/${reference.number}`;
  if (issue.sub_issues_summary?.total > 0) return true;
  if (fields.children === undefined && criteria) return false;
  const nativeChildren = await api(`${endpoint}/sub_issues?per_page=1`, undefined, true);
  if (nativeChildren?.length) return true;

  const key = referenceKey(reference);
  for (const line of (fields.children ?? '').split('\n')) {
    if (!/^\s*[-*+]\s+\[[ xX]\]/.test(line)) continue;
    for (const child of references(line, reference.repository)) {
      if (child.type === 'pull' || referenceKey(child) === key) continue;
      const item = await readChildIssue(child);
      if (item && !item.pull_request) return true;
    }
  }
  return false;
}

function evaluate(check, passed, warning) {
  check.applicable = true;
  if (!passed) check.warnings.push(warning);
}

async function inspectIssue(api, readIssue, readChildIssue, reference, checks) {
  const issue = await readIssue(reference);
  const key = referenceKey(reference);
  const accessible = issue && !issue.pull_request;
  evaluate(checks.issueAccess, accessible,
    `${key} could not be read as an Issue. Check that the link points to an existing Issue and that the workflow can access it.`);
  if (!accessible) return null;

  const fields = sections(issue.body);
  const criteria = meaningful(fields.criteria);
  const children = await hasTrackedChildren(api, readChildIssue, reference, issue, fields, criteria);
  const bug = issue.type?.name?.toLowerCase() === 'bug' ||
    issue.labels?.some((label) => label.name?.toLowerCase() === 'bug') || /^bug\s*:/i.test(issue.title ?? '') ||
    fields.reproduction !== undefined || fields.observed !== undefined;
  evaluate(checks.issueContext, meaningful(fields.summary) || meaningful(fields.intro),
    `${key} has no context. Add a description explaining the problem or intended change.`);
  evaluate(checks.acceptance, criteria || children,
    `${key} has no acceptance criteria or tracked child work. Add criteria that describe the expected outcome or link child Issues.`);
  if (fields.children !== undefined) evaluate(checks.workItems, children,
    `${key} has a Work items section without tracked child Issues. Link the child Issues in the checklist or use GitHub sub-Issues.`);
  evaluate(checks.issueMilestone, issue.milestone || hasException(fields.release, 'n/a'),
    `${key} has no release milestone. Assign the intended milestone or explain why it does not apply with \`Release: N/A — reason\`.`);
  if (bug) {
    evaluate(checks.reproduction, meaningful(fields.reproduction),
      `${key} has no steps to reproduce the bug. List the actions needed to reproduce it.`);
    evaluate(checks.observed, meaningful(fields.observed),
      `${key} has no observed result. Describe what actually happens when the bug occurs.`);
    evaluate(checks.expected, meaningful(fields.expected),
      `${key} has no expected result. Describe what should happen instead.`);
  }
  return issue;
}

async function checkStack(api, root, pr, repository, fields, titleReferences, bodyReferences, checks) {
  if (pr.base.ref === pr.base.repo.default_branch) return;
  const head = encodeURIComponent(`${pr.base.repo.owner.login}:${pr.base.ref}`);
  const parents = await api(`${root}/pulls?state=open&head=${head}&per_page=100`);
  const possibleParents = parents.filter((parent) => parent.state === 'open' && parent.number !== pr.number &&
    parent.head.ref === pr.base.ref && parent.head.repo?.full_name?.toLowerCase() === repository);
  const parentReferences = fields.parent === undefined ? bodyReferences : references(fields.parent, repository);
  if (possibleParents.length) {
    const parentNumbers = possibleParents.map(({ number }) => `#${number}`).join(', ');
    evaluate(checks.parent, possibleParents.some((parent) => parentReferences.some((item) =>
      item.repository === repository && item.number === parent.number)),
    `The description is missing a reference to the parent PR (${parentNumbers}). ` +
      'Link the preceding PR in the stack under `Stack parent`.');
  }
  evaluate(checks.closing, ![...titleReferences, ...bodyReferences].some((item) => item.closing),
    'This PR uses a closing keyword while targeting a branch other than the default branch. ' +
    'Replace it with a regular reference. Reserve closing keywords for the PR that completes the Issue on the default branch.');
}

function sameRelease(left, right) {
  if (left.repository === right.repository) return left.milestone.number === right.milestone.number;
  const title = left.milestone.title?.trim().toLowerCase();
  return Boolean(title && title === right.milestone.title?.trim().toLowerCase());
}

function checkMilestones(pr, repository, issues, fields, checks) {
  const exception = hasException(fields.release, 'cross-release');
  const milestones = issues.filter(({ issue }) => issue.milestone)
    .map(({ reference, issue }) => ({ ...reference, milestone: issue.milestone }));
  const title = ({ milestone }) => `\`${milestone.title.replace(/[\r\n\x60]/g, ' ')}\``;
  const issueRelease = (item) => `${referenceKey(item)} uses ${title(item)}`;
  const solution = 'Confirm the intended release and update the milestone that is incorrect. ' +
    'If the releases intentionally differ, add `Release: cross-release — reason` to the PR description.';
  if (milestones.length > 1) {
    if (exception) checks.issueAlignment.label += ' (documented exception)';
    evaluate(checks.issueAlignment, exception || milestones.every((left, index) =>
      milestones.slice(index + 1).every((right) => sameRelease(left, right))),
    `Associated Issues have different milestones: ${milestones.map(issueRelease).join('; ')}. ${solution}`);
  }
  if (pr.milestone && milestones.length) {
    if (exception) checks.prAlignment.label += ' (documented exception)';
    const prRelease = { repository, milestone: pr.milestone };
    for (const item of milestones) {
      evaluate(checks.prAlignment, exception || sameRelease(prRelease, item), `PR #${pr.number} uses ${title(prRelease)}, ` +
        `but ${issueRelease(item)}. ${solution}`);
    }
  }
}

async function hasReviewer(api, root, pr) {
  if (pr.requested_reviewers?.length || pr.requested_teams?.length) return true;

  for (let page = 1; ; page++) {
    const reviews = await api(`${root}/pulls/${pr.number}/reviews?per_page=100&page=${page}`);
    if (reviews.some(({ user, state }) => user && user.id !== pr.user?.id &&
      ['APPROVED', 'CHANGES_REQUESTED', 'COMMENTED'].includes(state))) return true;
    if (reviews.length < 100) return false;
  }
}

export async function inspectPullRequest({ repository, number, token, fetcher = fetch }) {
  if (!repositoryPattern.test(repository) || !Number.isSafeInteger(number) || number < 1 || !token) {
    throw new Error('GitHub repository, PR number or workflow token is missing.');
  }
  repository = repository.toLowerCase();
  const api = (path, body, optional) => request(fetcher, token, path, body, optional);
  const root = `/repos/${repository}`;
  const pr = await api(`${root}/pulls/${number}`);
  if (pr.draft || pr.state !== 'open') return { skipped: true, warnings: [], issues: [] };

  const check = (label) => ({ label, applicable: false, warnings: [] });
  const description = { summary: check('PR summary'), validation: check('Validation details') };
  const metadata = {
    reviewers: check('Reviewers'),
    prMilestone: check('PR milestone'),
    association: check('Issue linked in Development'),
    issueAccess: check('Linked Issue accessible to the workflow'),
    issueContext: check('Issue context or description'),
    acceptance: check('Acceptance criteria or tracked child work'),
    workItems: check('Child Issue links in Work items'),
    issueMilestone: check('Issue milestone'),
    reproduction: check('Bug reproduction steps'),
    observed: check('Observed bug result'),
    expected: check('Expected bug result'),
    issueAlignment: check('Milestone alignment across linked Issues'),
    prAlignment: check('Milestone alignment between the PR and linked Issues'),
  };
  const stack = { parent: check('Parent PR reference'), closing: check('Closing keywords in an intermediate PR') };
  const fields = sections(pr.body);
  evaluate(description.summary, meaningful(fields.summary) || meaningful(fields.intro),
    'The description has no summary. Add a short summary of the change.');
  evaluate(description.validation, meaningful(fields.validation),
    'The description has no validation details. Describe how the change was verified under Validation or Testing.');
  evaluate(metadata.reviewers, await hasReviewer(api, root, pr),
    'The PR has no requested reviewer or eligible submitted review. Request a review from a reviewer or team.');
  evaluate(metadata.prMilestone, pr.milestone, 'The PR has no release milestone. Set the intended milestone on the PR.');
  const titleReferences = references(pr.title, repository);
  const bodyReferences = references(pr.body, repository);
  const linked = await linkedIssues(api, repository, number);
  const issueException = !linked.length && hasException(fields.issue, 'n/a');
  if (issueException) metadata.association.label = 'Issue association (documented exception)';
  evaluate(metadata.association, linked.length || issueException, 'No Issue is linked. Link the associated Issue under **Development** on this PR. ' +
    'Use `Issue: N/A — reason` only when no Issue is associated with this implementation. ' +
    'Reserve this exception for occasional cases.');

  const limits = check('Issue lookup coverage');
  if (linked.length > referenceLimit) {
    evaluate(limits, false, `Checked only the first ${referenceLimit} Issues linked in Development. ` +
      'Review the remaining linked Issues separately.');
  }

  let childLookups = 0;
  let childLimitReached = false;
  const cache = new Map();
  function readIssue(reference) {
    const key = referenceKey(reference);
    if (!cache.has(key)) cache.set(key, api(`/repos/${reference.repository}/issues/${reference.number}`, undefined, true));
    return cache.get(key);
  }
  function readChildIssue(reference) {
    if (!cache.has(referenceKey(reference))) {
      if (childLookups >= referenceLimit) {
        childLimitReached = true;
        return null;
      }
      childLookups++;
    }
    return readIssue(reference);
  }
  const issues = [];
  for (const reference of linked.slice(0, referenceLimit)) {
    const issue = await inspectIssue(api, readIssue, readChildIssue, reference, metadata);
    if (issue) issues.push({ reference, issue });
  }
  if (childLimitReached) evaluate(limits, false, `Child Issue lookups reached the limit of ${referenceLimit}. ` +
    'Verify the remaining child Issues separately.');
  if (limits.applicable) metadata.limits = limits;

  checkMilestones(pr, repository, issues, fields, metadata);
  await checkStack(api, root, pr, repository, fields, titleReferences, bodyReferences, stack);
  const groups = [
    { title: 'Description', checks: Object.values(description) },
    { title: 'Metadata', checks: Object.values(metadata) },
    { title: 'PR stack rules', checks: Object.values(stack) },
  ];
  const checks = groups.flatMap((group) => group.checks);
  const warnings = checks.flatMap((check) => check.warnings);
  return { skipped: false, warnings, groups, issues: issues.map(({ reference }) => referenceKey(reference)) };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    const event = JSON.parse(readFileSync(process.env.GITHUB_EVENT_PATH, 'utf8'));
    const result = await inspectPullRequest({ repository: process.env.GITHUB_REPOSITORY,
      number: event.pull_request?.number, token: process.env.GH_TOKEN });
    const outcome = result.skipped ? 'PR is a draft or is no longer open.' :
      `Issues checked: ${result.issues.join(', ') || 'none'}.`;
    const findings = result.warnings.length || result.skipped ? [] : ['', 'No metadata warnings.'];
    const checklist = (result.groups ?? []).flatMap(({ title, checks }) => [
      '', `### ${title}`, '',
      ...checks.flatMap(({ label, warnings, applicable }) => {
        if (warnings.length) return [`- ⚠️ ${label}`, ...warnings.map((warning) => `  - ${warning}`)];
        return [`- ${applicable ? '✅' : '➖'} ${label}`];
      }),
    ]);
    const summary = ['## PR metadata', '', outcome, ...findings, ...checklist].join('\n');
    console.log(summary);
    for (const warning of result.warnings) console.log(`::warning::${warning}`);
    if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `${summary}\n`);
  } catch (error) {
    const frames = String(error?.stack ?? '').split('\n').slice(1)
      .flatMap((line) => line.match(/check-pr-metadata\.mjs:\d+:\d+/g) ?? []).slice(0, 3);
    console.error(error instanceof CheckError ? error.message :
      ['PR metadata check could not complete.', ...frames].join('\n'));
    process.exitCode = 1;
  }
}
