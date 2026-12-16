import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, rmdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { inspectPullRequest } from './check-pr-metadata.mjs';

const repository = 'example/plugins';
const release = { number: 3, title: 'CodeReview 1.3.0' };
const base = { owner: { login: 'example' }, full_name: repository, default_branch: 'main' };
const linkedIssue = (number, nameWithOwner = repository) => ({ number, repository: { nameWithOwner } });

function fixture() {
  const pr = { number: 5, title: 'Validate DEE references (#40)', state: 'open', draft: false,
    body: 'Validate references against the deployment manifest.\n\nValidation: Ran the .NET tests.',
    base: { ref: 'main', repo: base }, milestone: release, user: { id: 1 },
    requested_reviewers: [{ id: 2 }], requested_teams: [] };
  const reviews = [];
  const issues = new Map([[40, { number: 40, title: 'Validate references', milestone: release,
    body: '**Description**\nValidate references across deployment folders.\n\n**Acceptance criteria**\n- [ ] Report missing references.' }]]);
  const subIssues = new Map();
  const parents = [];
  const connections = [{ nodes: [linkedIssue(40)], pageInfo: { hasNextPage: false, endCursor: null } }];
  const requests = [];
  const statuses = new Map();
  async function fetcher(url, options) {
    const request = new URL(url);
    requests.push(request.pathname + request.search);
    if (statuses.has(request.pathname)) return Response.json({}, { status: statuses.get(request.pathname) });
    if (request.pathname === '/graphql') {
      assert.equal(options.method, 'POST');
      const { variables, query } = JSON.parse(options.body);
      assert.match(query, /closingIssuesReferences/);
      assert.equal(variables.number, 5);
      const connection = connections[variables.after === 'next' ? 1 : 0];
      return Response.json({ data: { repository: { pullRequest: { closingIssuesReferences: connection } } } });
    }
    assert.equal(options.method, 'GET');
    if (request.pathname.endsWith('/pulls/5')) return Response.json(pr);
    if (request.pathname.endsWith('/pulls/5/reviews')) return Response.json(reviews);
    if (request.pathname.endsWith('/pulls')) {
      assert.equal(request.searchParams.get('head'), `example:${pr.base.ref}`);
      assert.equal(request.searchParams.get('state'), 'open');
      return Response.json(parents);
    }
    const child = request.pathname.match(/\/issues\/(\d+)\/sub_issues$/);
    if (child) return Response.json(subIssues.get(Number(child[1])) ?? []);
    const issue = request.pathname.match(/\/issues\/(\d+)$/);
    if (issue) {
      const result = issues.get(Number(issue[1]));
      return result ? Response.json(result) : Response.json({}, { status: 404 });
    }
    assert.fail(`Unexpected API request: ${request.pathname}`);
  }
  return { pr, issues, subIssues, parents, connections, requests, statuses, reviews,
    run: () => inspectPullRequest({ repository, number: 5, token: 'fixture', fetcher }) };
}

test('a Development link satisfies Issue association without a title or body reference', async () => {
  const { pr, run } = fixture();
  pr.title = 'Validate DEE references';
  const result = await run();
  assert.deepEqual(result.warnings, []);
  assert.deepEqual(result.issues, ['example/plugins#40']);
  assert.deepEqual(result.groups.map(({ title }) => title), ['Description', 'Metadata', 'PR stack rules']);
  assert.deepEqual(result.groups.flatMap(({ checks }) => checks).filter(({ applicable }) => applicable).map(({ label }) => label),
    ['PR summary', 'Validation details', 'Reviewers', 'PR milestone', 'Issue linked in Development',
      'Linked Issue accessible to the workflow', 'Issue context or description', 'Acceptance criteria or tracked child work',
      'Issue milestone', 'Milestone alignment between the PR and linked Issues']);
});

test('warns when the PR itself has no milestone or reviewer', async () => {
  const { pr, reviews, run } = fixture();
  pr.milestone = null;
  pr.requested_reviewers = [];
  reviews.push({ user: pr.user, state: 'COMMENTED' }, { user: { id: 2 }, state: 'PENDING' });
  const result = await run();
  const failed = result.groups.flatMap(({ checks }) => checks).filter(({ warnings }) => warnings.length);
  assert.deepEqual(failed.map(({ label }) => label), ['Reviewers', 'PR milestone']);
  assert.match(failed[0].warnings[0], /no requested reviewer.*Request a review/);
  assert.match(failed[1].warnings[0], /no release milestone.*Set the intended milestone/);
});

test('a requested team or a submitted review satisfies the reviewer check', async () => {
  const { pr, reviews, run } = fixture();
  pr.requested_reviewers = [];
  pr.requested_teams = [{ id: 3 }];
  assert.deepEqual((await run()).warnings, []);
  pr.requested_teams = [];
  reviews.push({ user: { id: 2 }, state: 'APPROVED' });
  assert.deepEqual((await run()).warnings, []);
});

test('drafts skip issue lookups', async () => {
  const { pr, run, requests } = fixture();
  pr.draft = true;
  assert.equal((await run()).skipped, true);
  assert.deepEqual(requests, ['/repos/example/plugins/pulls/5']);
});

test('official links are paginated and plain PR references are ignored', async () => {
  const { pr, issues, connections, run } = fixture();
  pr.title = 'Validate DEE references';
  pr.body += '\nRelated PR #12.';
  issues.set(12, { number: 12, pull_request: {} });
  issues.set(41, { ...issues.get(40), number: 41 });
  connections.splice(0, 1,
    { nodes: [{ number: 40, repository: { nameWithOwner: repository } }], pageInfo: { hasNextPage: true, endCursor: 'next' } },
    { nodes: [{ number: 41, repository: { nameWithOwner: repository } }], pageInfo: { hasNextPage: false } });
  const result = await run();
  assert.deepEqual(result.issues, ['example/plugins#40', 'example/plugins#41']);
  assert.deepEqual(result.warnings, []);
});

function stackFixture() {
  const data = fixture();
  data.pr.base.ref = 'stack/previous';
  data.parents.push({ number: 12, state: 'open', head: { ref: 'stack/previous', repo: base } });
  return data;
}

test('a closing keyword in the description or title of an intermediate PR warns', async (t) => {
  for (const field of ['title', 'body']) {
    await t.test(field, async () => {
      const { pr, run } = stackFixture();
      pr[field] += '\nFixes #40';
      const { warnings } = await run();
      assert.ok(warnings.some((warning) => warning.includes('Link the preceding PR')));
      assert.ok(warnings.some((warning) => warning.includes('Reserve closing keywords')));
    });
  }
});

test('an explicit Stack parent field takes precedence over incidental PR references', async () => {
  const { pr, run } = stackFixture();
  pr.body += '\nSee PR #12 for context.';
  assert.deepEqual((await run()).warnings, []);
  pr.body += '\nStack parent: PR #15';
  assert.ok((await run()).warnings.some((warning) => warning.includes('Link the preceding PR')));
  pr.body = pr.body.replace('#15', '#12');
  assert.deepEqual((await run()).warnings, []);
});

test('a historical closed PR does not turn a release branch into a stack', async () => {
  const { pr, parents, run } = fixture();
  pr.base.ref = 'release/1';
  parents.push({ number: 12, state: 'closed', head: { ref: 'release/1', repo: base } });
  assert.deepEqual((await run()).warnings, []);
});

test('only an explicit cross-release exception suppresses conflicting milestones', async (t) => {
  for (const [exception, conflicts] of [['', true], ['N/A — planned later', true],
    ['cross-release — shared tooling', false]]) {
    await t.test(exception || 'no exception', async () => {
      const { pr, issues, connections, run } = fixture();
      pr.milestone = release;
      pr.body += `\nRelease: ${exception}`;
      connections[0].nodes.push(linkedIssue(41));
      issues.set(41, { ...issues.get(40), number: 41, milestone: { number: 4, title: 'Audit v0.2.0' } });
      const { groups } = await run();
      const { checks } = groups.find(({ title }) => title === 'Metadata');
      const byLabel = (label) => checks.find((check) => check.label.startsWith(label));
      assert.equal(Boolean(byLabel('Milestone alignment across').warnings.length), conflicts);
      const [mismatch] = byLabel('Milestone alignment between').warnings;
      if (conflicts) {
        assert.match(mismatch, /PR #5 uses `CodeReview 1\.3\.0`, but example\/plugins#41 uses `Audit v0\.2\.0`/);
        assert.match(mismatch, /update the milestone.*Release: cross-release/);
      } else {
        assert.equal(mismatch, undefined);
      }
    });
  }
});

test('cross-repository milestones use the release title across repositories', async () => {
  const { pr, issues, connections, run } = fixture();
  pr.milestone = release;
  connections[0].nodes.splice(0, 1, linkedIssue(50, 'example/other'));
  issues.set(50, { ...issues.get(40), number: 50, milestone: { number: 89, title: ' codereview 1.3.0 ' } });
  assert.deepEqual((await run()).warnings, []);
});

test('recognises bugs and checks the reproduction, observed and expected result', async () => {
  const { issues, run } = fixture();
  const issue = issues.get(40);
  issue.labels = [{ name: 'bug' }];
  const result = await run();
  for (const field of ['steps to reproduce', 'observed result', 'expected result']) {
    assert.ok(result.warnings.some((warning) => warning.includes(field)));
  }
  issue.body += '\n## Steps to reproduce\nScan the fixture.\n## Actual behavior\nThe scanner crashes.\n## Expected result\nAn actionable diagnostic is returned.';
  assert.deepEqual((await run()).warnings, []);
});

test('accepts native sub-issues or a checklist of actual Issues for aggregators', async () => {
  const { issues, subIssues, run } = fixture();
  issues.get(40).body = 'Deliver related scanner improvements.';
  subIssues.set(40, [{ number: 41 }]);
  assert.deepEqual((await run()).warnings, []);
  subIssues.clear();
  issues.get(40).body += '\n## Work items\n- [ ] #41';
  issues.set(41, { number: 41, title: 'Actual child issue' });
  assert.deepEqual((await run()).warnings, []);
  issues.delete(41);
  const { warnings } = await run();
  assert.equal(warnings.length, 2);
  assert.match(warnings[0], /no acceptance criteria.*Add criteria/);
  assert.match(warnings[1], /Work items section without tracked child Issues.*Link the child Issues/);
});

test('a valid Issue number or URL in the PR text does not replace a Development link', async () => {
  const { pr, connections, requests, run } = fixture();
  connections[0].nodes = [];
  pr.body += '\nIssue: #40\nhttps://github.com/example/plugins/issues/40';
  const { warnings } = await run();
  assert.equal(warnings.length, 1);
  assert.match(warnings[0], /Development.*only when no Issue is associated.*occasional cases/);
  assert.ok(!requests.some((request) => request.includes('/issues/')));
});

test('an Issue exception accepts N/A with a reason only', async (t) => {
  for (const [exception, valid] of [['N/A — repository maintenance', true],
    ['cross-release — repository maintenance', false], ['N/A', false]]) {
    await t.test(exception, async () => {
      const { pr, connections, run } = fixture();
      connections[0].nodes = [];
      pr.title = 'Repository maintenance';
      pr.body += `\nIssue: ${exception}`;
      assert.equal((await run()).warnings.some((warning) => warning.includes('Development')), !valid);
    });
  }
});

test('a sub-issue 404 falls back to the checklist and stops at the first valid Issue', async () => {
  const { issues, requests, statuses, run } = fixture();
  issues.get(40).body = 'Deliver related improvements.\n## Work items\n- [ ] #41\n- [ ] #42';
  issues.set(41, { number: 41 });
  statuses.set('/repos/example/plugins/issues/40/sub_issues', 404);
  assert.deepEqual((await run()).warnings, []);
  assert.ok(!requests.some((request) => request.endsWith('/issues/42')));
});

test('non-404 API errors fail the check, including the sub-issues endpoint', async (t) => {
  for (const [endpoint, status] of [['/graphql', 403], ['/repos/example/plugins/issues/40/sub_issues', 500]]) {
    await t.test(`${endpoint} HTTP ${status}`, async () => {
      const { issues, statuses, run } = fixture();
      issues.get(40).body = 'Deliver related improvements.';
      statuses.set(endpoint, status);
      await assert.rejects(run(), new RegExp(`GitHub API request failed \\(HTTP ${status}\\)`));
    });
  }
});

test('only unique Development links count toward the Issue lookup limit', async () => {
  const { pr, connections, requests, run } = fixture();
  const incidental = Array.from({ length: 40 }, (_, index) => `#${200 + index}`).join(' ');
  pr.title = 'Reference selection';
  pr.body = `Explain the issue with ${incidental}.\nValidation: Ran tests.\nIssue: #40`;
  connections[0].nodes.push(linkedIssue(40), ...Array.from({ length: 20 }, (_, i) => linkedIssue(50 + i)));
  const result = await run();
  assert.deepEqual(result.issues, ['example/plugins#40']);
  assert.equal(requests.filter((request) => /\/issues\/\d+$/.test(request)).length, 20);
  assert.ok(result.warnings.some((warning) => warning.includes('only the first 20 Issues linked in Development')));
});

test('the CLI writes a Summary and emits a warning without failing', (t) => {
  const folder = mkdtempSync(join(tmpdir(), 'pr-metadata-test-'));
  const event = join(folder, 'event.json');
  const summary = join(folder, 'summary.md');
  t.after(() => {
    rmSync(event, { force: true });
    rmSync(summary, { force: true });
    rmdirSync(folder);
  });
  writeFileSync(event, JSON.stringify({ pull_request: { number: 5 } }));
  const mock = `globalThis.fetch = async (url) => {
    if (url.endsWith('/pulls/5')) return Response.json({number:5, state:'open', title:'Maintenance',
      body:'Update docs.\\nIssue: N/A — repository maintenance.', base:{ref:'main',repo:{default_branch:'main'}}});
    if (url.includes('/pulls/5/reviews?')) return Response.json([]);
    if (url.endsWith('/graphql')) return Response.json({data:{repository:{pullRequest:{closingIssuesReferences:{
      nodes:[], pageInfo:{hasNextPage:false}}}}}});
    return Response.json({}, {status:500});
  };`;
  const script = fileURLToPath(new URL('./check-pr-metadata.mjs', import.meta.url));
  const run = spawnSync(process.execPath, ['--import', `data:text/javascript,${encodeURIComponent(mock)}`, script], {
    encoding: 'utf8', env: { ...process.env, GITHUB_EVENT_PATH: event, GITHUB_STEP_SUMMARY: summary,
      GITHUB_REPOSITORY: repository, GH_TOKEN: 'fixture' },
  });
  assert.equal(run.status, 0, run.stderr);
  assert.match(run.stdout, /::warning::.*Describe how the change was verified/);
  const rendered = readFileSync(summary, 'utf8');
  assert.match(rendered,
    /### Description\r?\n\r?\n- ✅ PR summary\r?\n- ⚠️ Validation details\r?\n  - .*Describe how the change was verified/);
  assert.match(rendered, /### Metadata/);
  assert.match(rendered, /### PR stack rules\r?\n\r?\n- ➖ Parent PR reference\r?\n- ➖ Closing keywords in an intermediate PR\r?\n$/);
  assert.doesNotMatch(rendered, /<details>/);
});
