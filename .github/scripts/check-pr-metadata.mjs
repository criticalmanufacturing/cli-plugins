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
  const linked = [];
  let after = null;
  do {
    const result = await api('/graphql', { query: linkedIssuesQuery, variables: { owner, name, number, after } });
    const connection = result.data?.repository?.pullRequest?.closingIssuesReferences;
    if (result.errors?.length || !connection) throw new CheckError('GitHub could not read the PR’s linked Issues.');
    for (const issue of connection.nodes) {
      linked.push({ repository: issue.repository.nameWithOwner.toLowerCase(), number: issue.number });
    }
    after = connection.pageInfo.hasNextPage ? connection.pageInfo.endCursor : null;
  } while (after);
  return linked;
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
  const explicit = reference.type === 'issues' || reference.closing || reference.declared;
  if (!issue || issue.pull_request) {
    if (explicit) warnings.push(`${key}: verify that the Issue exists and is visible to the workflow.`);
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

function collectIssueCandidates(repository, number, titleReferences, bodyReferences, declaredReferences, linked) {
  const candidates = new Map();
  const explicit = [...linked, ...declaredReferences].map((item) => ({ ...item, declared: true }));
  const textual = [...titleReferences, ...bodyReferences];
  const priority = [...explicit, ...textual.filter((item) => item.type === 'issues' || item.closing)];
  for (const reference of [...priority, ...textual]) {
    const key = referenceKey(reference);
    if (reference.type === 'pull' || key === referenceKey({ repository, number })) continue;
    const previous = candidates.get(key);
    candidates.set(key, {
      ...reference, type: reference.type ?? previous?.type, closing: reference.closing || previous?.closing,
      declared: reference.declared || previous?.declared,
    });
  }
  return [...candidates.values()];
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
    .map(({ reference, issue }) => ({ repository: reference.repository, milestone: issue.milestone }));
  if (milestones.some((left, index) => milestones.slice(index + 1).some((right) => !sameRelease(left, right)))) {
    warnings.push('Associated Issues have different milestones. Confirm the release or document a cross-release exception.');
  }
  if (pr.milestone && milestones.some((item) => !sameRelease({ repository, milestone: pr.milestone }, item))) {
    warnings.push('The PR milestone differs from an associated Issue milestone. Confirm the intended release.');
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

  const warnings = [];
  const passed = [];
  function record(ok, label, warning) {
    if (ok) passed.push(label);
    else warnings.push(warning);
  }
  const fields = sections(pr.body);
  record(meaningful(fields.summary) || meaningful(fields.intro), 'PR summary', 'Add a short summary of the change.');
  record(meaningful(fields.validation), 'Validation', 'Describe how the change was verified under Validation or Testing.');
  record(pr.milestone, 'PR milestone', 'Set a release milestone on the PR.');
  record(await hasReviewer(api, root, pr), 'Reviewers', 'Request a review from a reviewer or team.');
  const titleReferences = references(pr.title, repository);
  const bodyReferences = references(pr.body, repository);
  const linked = await linkedIssues(api, repository, number);
  const candidates = collectIssueCandidates(repository, number, titleReferences, bodyReferences,
    references(fields.issue, repository), linked);
  if (candidates.length > referenceLimit) {
    warnings.push(`Checked only the first ${referenceLimit} unique Issue references, prioritizing explicit links.`);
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
  const warningsBeforeIssues = warnings.length;
  for (const candidate of candidates.slice(0, referenceLimit)) {
    const issue = await inspectIssue(api, readIssue, readChildIssue, candidate, warnings);
    if (issue) issues.push({ reference: candidate, issue });
  }
  if (childLimitReached) warnings.push(`Child Issue lookups reached the limit of ${referenceLimit}.`);
  if (!issues.length && !hasException(fields.issue, 'n/a')) {
    warnings.push('Link an Issue or document an exception as `Issue: N/A — reason`.');
  } else {
    passed.push(issues.length ? 'Issue association' : 'Issue association (documented exception)');
  }
  if (issues.length && candidates.length <= referenceLimit && warnings.length === warningsBeforeIssues) {
    passed.push('Linked Issue metadata');
  }
  const warningsBeforeStack = warnings.length;
  await checkStack(api, root, pr, repository, fields, titleReferences, bodyReferences, warnings);
  if (pr.base.ref !== pr.base.repo.default_branch && warnings.length === warningsBeforeStack) {
    passed.push('PR stack rules');
  }
  const warningsBeforeMilestones = warnings.length;
  checkMilestones(pr, repository, issues, fields, warnings);
  if (issues.some(({ issue }) => issue.milestone) && pr.milestone && warnings.length === warningsBeforeMilestones) {
    passed.push(hasException(fields.release, 'cross-release') ?
      'Milestone alignment (documented exception)' : 'Milestone alignment');
  }

  return { skipped: false, warnings, passed, issues: issues.map(({ reference }) => referenceKey(reference)) };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    const event = JSON.parse(readFileSync(process.env.GITHUB_EVENT_PATH, 'utf8'));
    const result = await inspectPullRequest({ repository: process.env.GITHUB_REPOSITORY,
      number: event.pull_request?.number, token: process.env.GH_TOKEN });
    const outcome = result.skipped ? 'PR is a draft or is no longer open.' :
      `Issues checked: ${result.issues.join(', ') || 'none'}.`;
    const findings = result.warnings.length ? result.warnings.map((warning) => `- ${warning}`) : ['No metadata warnings.'];
    const passed = result.passed?.length ? ['', '### Passed', '', ...result.passed.map((label) => `- ✅ ${label}`)] : [];
    const summary = ['## PR metadata', '', outcome, '', ...findings, ...passed].join('\n');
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
