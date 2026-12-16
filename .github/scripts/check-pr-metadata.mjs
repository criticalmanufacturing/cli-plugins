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

async function inspectIssue(api, readIssue, readChildIssue, reference, warnings) {
  const issue = await readIssue(reference);
  const key = referenceKey(reference);
  if (!issue || issue.pull_request) {
    warnings.push(`${key}: verify that the Issue exists and is visible to the workflow.`);
    return null;
  }

  const fields = sections(issue.body);
  const criteria = meaningful(fields.criteria);
  const children = await hasTrackedChildren(api, readChildIssue, reference, issue, fields, criteria);
  const bug = issue.type?.name?.toLowerCase() === 'bug' ||
    issue.labels?.some((label) => label.name?.toLowerCase() === 'bug') || /^bug\s*:/i.test(issue.title ?? '') ||
    fields.reproduction !== undefined || fields.observed !== undefined;
  if (!meaningful(fields.summary) && !meaningful(fields.intro)) {
    warnings.push(`${key}: add context or a description.`);
  }
  if (!criteria && !children) {
    const outcome = bug || meaningful(fields.expected) ? '' : ' that describe the expected outcome';
    warnings.push(`${key}: add acceptance criteria${outcome} or tracked child work.`);
  }
  if (fields.children !== undefined && !children && criteria) {
    warnings.push(`${key}: link the child Issues in Work items.`);
  }
  if (!issue.milestone && !hasException(fields.release, 'n/a')) {
    warnings.push(`${key}: set a release milestone or explain why it is not assigned.`);
  }
  if (bug) {
    if (!meaningful(fields.reproduction)) warnings.push(`${key}: add steps to reproduce the bug.`);
    if (!meaningful(fields.observed)) warnings.push(`${key}: describe the observed result.`);
    if (!meaningful(fields.expected)) warnings.push(`${key}: describe the expected result.`);
  }
  return issue;
}

async function checkStack(api, root, pr, repository, fields, titleReferences, bodyReferences, warnings) {
  if (pr.base.ref === pr.base.repo.default_branch) return;
  const head = encodeURIComponent(`${pr.base.repo.owner.login}:${pr.base.ref}`);
  const parents = await api(`${root}/pulls?state=open&head=${head}&per_page=100`);
  const possibleParents = parents.filter((parent) => parent.state === 'open' && parent.number !== pr.number &&
    parent.head.ref === pr.base.ref && parent.head.repo?.full_name?.toLowerCase() === repository);
  const parentReferences = fields.parent === undefined ? bodyReferences : references(fields.parent, repository);
  if (possibleParents.length && !possibleParents.some((parent) => parentReferences.some((item) =>
    item.repository === repository && item.number === parent.number))) {
    warnings.push('Link the preceding PR in the stack in the description, for example under Stack parent.');
  }
  if ([...titleReferences, ...bodyReferences].some((item) => item.closing)) {
    warnings.push('Use a regular Issue reference on this base branch. Reserve closing keywords for the PR ' +
      'that completes the Issue on the default branch.');
  }
}

function sameRelease(left, right) {
  if (left.repository === right.repository) return left.milestone.number === right.milestone.number;
  const title = left.milestone.title?.trim().toLowerCase();
  return Boolean(title && title === right.milestone.title?.trim().toLowerCase());
}

function checkMilestones(pr, repository, issues, fields, warnings) {
  if (hasException(fields.release, 'cross-release')) return;
  const milestones = issues.filter(({ issue }) => issue.milestone)
    .map(({ reference, issue }) => ({ ...reference, milestone: issue.milestone }));
  const title = ({ milestone }) => `\`${milestone.title.replace(/[\r\n\x60]/g, ' ')}\``;
  const issueRelease = (item) => `${referenceKey(item)} uses ${title(item)}`;
  const solution = 'Confirm the intended release and update the milestone that is incorrect. ' +
    'If the releases intentionally differ, add `Release: cross-release — reason` to the PR description.';
  if (milestones.some((left, index) => milestones.slice(index + 1).some((right) => !sameRelease(left, right)))) {
    warnings.push(`Associated Issues have different milestones: ${milestones.map(issueRelease).join('; ')}. ${solution}`);
  }
  if (pr.milestone) {
    const prRelease = { repository, milestone: pr.milestone };
    for (const item of milestones.filter((item) => !sameRelease(prRelease, item))) {
      warnings.push(`The PR milestone differs from the Issue milestone: PR #${pr.number} uses ${title(prRelease)}, ` +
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

  const checks = [];
  function record(label, warnings = [], notApplicable) {
    checks.push({ label, warnings, notApplicable });
  }
  const fields = sections(pr.body);
  record('PR summary', meaningful(fields.summary) || meaningful(fields.intro) ? [] :
    ['The description has no summary. Add a short summary of the change.']);
  record('Validation', meaningful(fields.validation) ? [] :
    ['The description has no validation details. Describe how the change was verified under Validation or Testing.']);
  record('PR milestone', pr.milestone ? [] : ['Set a release milestone on the PR.']);
  record('Reviewers', await hasReviewer(api, root, pr) ? [] : ['Request a review from a reviewer or team.']);
  const titleReferences = references(pr.title, repository);
  const bodyReferences = references(pr.body, repository);
  const linked = await linkedIssues(api, repository, number);
  if (linked.length) record('Issue linked in Development');
  else if (hasException(fields.issue, 'n/a')) record('Issue association (documented exception)');
  else record('Issue association', ['Link the associated Issue under **Development** on this PR. ' +
    'Use `Issue: N/A — reason` only when no Issue is associated with this implementation. ' +
    'Reserve this exception for occasional cases.']);

  const issueWarnings = [];
  if (linked.length > referenceLimit) {
    issueWarnings.push(`Checked only the first ${referenceLimit} Issues linked in Development.`);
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
    const issue = await inspectIssue(api, readIssue, readChildIssue, reference, issueWarnings);
    if (issue) issues.push({ reference, issue });
  }
  if (childLimitReached) issueWarnings.push(`Child Issue lookups reached the limit of ${referenceLimit}.`);
  record('Linked Issue metadata', issueWarnings, linked.length ? undefined : 'no linked Issue');

  const milestoneWarnings = [];
  checkMilestones(pr, repository, issues, fields, milestoneWarnings);
  const issueMilestoneCount = issues.filter(({ issue }) => issue.milestone).length;
  record(hasException(fields.release, 'cross-release') ? 'Milestone alignment (documented exception)' : 'Milestone alignment',
    milestoneWarnings, issueMilestoneCount > 1 || (pr.milestone && issueMilestoneCount) ? undefined : 'no milestones to compare');

  const stackWarnings = [];
  await checkStack(api, root, pr, repository, fields, titleReferences, bodyReferences, stackWarnings);
  record('PR stack rules', stackWarnings, pr.base.ref === pr.base.repo.default_branch ? 'targets the default branch' : undefined);

  const warnings = checks.flatMap((check) => check.warnings);
  return { skipped: false, warnings, checks, issues: issues.map(({ reference }) => referenceKey(reference)) };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    const event = JSON.parse(readFileSync(process.env.GITHUB_EVENT_PATH, 'utf8'));
    const result = await inspectPullRequest({ repository: process.env.GITHUB_REPOSITORY,
      number: event.pull_request?.number, token: process.env.GH_TOKEN });
    const outcome = result.skipped ? 'PR is a draft or is no longer open.' :
      `Issues checked: ${result.issues.join(', ') || 'none'}.`;
    const findings = result.warnings.length || result.skipped ? [] : ['', 'No metadata warnings.'];
    const checklist = (result.checks ?? []).flatMap(({ label, warnings, notApplicable }) => {
      if (warnings.length) return [`- ⚠️ ${label}`, ...warnings.map((warning) => `  - ${warning}`)];
      return [notApplicable ? `- ➖ ${label} (${notApplicable})` : `- ✅ ${label}`];
    });
    const summary = ['## PR metadata', '', outcome, ...findings,
      ...(checklist.length ? ['', '### Checks', '', ...checklist] : [])].join('\n');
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
