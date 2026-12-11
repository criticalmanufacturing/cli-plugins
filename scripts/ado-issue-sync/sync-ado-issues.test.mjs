import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import {
  mkdtempSync,
  readFileSync,
  rmSync,
  rmdirSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { sync } from "./sync-ado-issues.mjs";
import { acquireApplyLock } from "./sync-ado-issues-lock.mjs";

function fixture(version = "1.3.0", milestoneNumber = 3) {
  const config = {
    name: "CodeReview",
    azureDevOps: {
      organization: "private-example",
      project: "Private Project",
      epicTitlePrefix: "cmf-codereview v{version}",
    },
    github: {
      repository: "criticalmanufacturing/cli-plugins",
      labels: ["cmf-codereview"],
      project: {
        owner: "criticalmanufacturing",
        number: 9,
        title: "Code Reviewer",
      },
      milestoneTitle: "cmf-codereview {version}",
    },
    adoEpicId: 100001,
    version,
    githubMilestoneNumber: milestoneNumber,
    identityKey: "ab".repeat(32),
    existingIssues: { 100002: 42 },
    githubOnlyIssues: [],
  };
  const milestone = {
    number: milestoneNumber,
    title: "cmf-codereview " + version,
    state: "open",
  };
  const item = (id, type, title) => ({
    id,
    fields: {
      "System.TeamProject": config.azureDevOps.project,
      "System.WorkItemType": type,
      "System.Title": title,
      "System.State": "New",
    },
  });
  const items = [
    item(100001, "Epic", "cmf-codereview v" + version + " - Example"),
    item(100002, "Feature", "Renamed existing feature"),
    item(100003, "User Story", "Untagged new story"),
    item(100004, "Test Case", "Unsupported work item type"),
    item(100005, "User Story", "Story under a different Epic"),
  ];
  const link = (source, target) => ({
    rel: "System.LinkTypes.Hierarchy-Forward",
    source: { id: source },
    target: { id: target },
  });
  const issues = [
    {
      number: 42,
      id: 1042,
      state: "closed",
      milestone,
      labels: [{ name: "cmf-codereview" }],
      title: "Existing manual issue",
      body: "Keep this description.\r\n",
    },
    { number: 44, pull_request: {}, milestone },
  ];
  const created = [];
  const updated = [];
  const attached = [];
  const parentByChild = new Map();
  const projectMembers = new Set([1042]);
  const placementWrites = [];
  const remote = {
    milestoneExists: true,
    repository: "criticalmanufacturing/cli-plugins",
    project: {
      owner: "criticalmanufacturing",
      number: 9,
      title: "Code Reviewer",
    },
    labels: ["cmf-codereview"],
  };
  const reports = [];

  async function fetcher(url, options) {
    const { pathname, searchParams } = new URL(url);
    const body = options.body && JSON.parse(options.body);
    const repositoryPath = `/repos/${remote.repository}`;
    if (pathname.startsWith("/repos/")) {
      assert.ok(
        pathname === repositoryPath ||
          pathname.startsWith(repositoryPath + "/"),
      );
    }
    if (remote.failure && pathname.endsWith(remote.failure.path)) {
      return Response.json(remote.failure.payload, {
        status: remote.failure.status,
        headers: remote.failure.headers,
      });
    }
    if (pathname.endsWith("/wiql")) {
      assert.match(body.query, /100001/);
      assert.ok(body.query.includes("MODE (Recursive)"));
      return Response.json({
        workItemRelations: [
          link(100001, 100002),
          link(100002, 100003),
          link(100001, 100004),
          link(999999, 100005),
        ],
      });
    }
    if (pathname.endsWith("/workitemsbatch")) {
      assert.deepEqual(body.ids, [100001, 100002, 100004, 100003]);
      assert.ok(body.fields.includes("System.State"));
      return Response.json({
        value: items.filter((workItem) => body.ids.includes(workItem.id)),
      });
    }
    if (pathname.endsWith("/milestones/" + milestoneNumber)) {
      return remote.milestoneExists
        ? Response.json(milestone)
        : new Response(null, { status: 404 });
    }
    if (pathname.endsWith("/milestones")) {
      if (options.method === "GET")
        return Response.json(remote.milestoneExists ? [milestone] : []);
      assert.deepEqual(body, { title: milestone.title });
      remote.milestoneExists = true;
      placementWrites.push("create milestone");
      return Response.json(milestone, { status: 201 });
    }
    const label = remote.labels.find(
      (name) =>
        pathname === `${repositoryPath}/labels/${encodeURIComponent(name)}`,
    );
    if (label) return Response.json({ name: label });
    const projectPath =
      remote.project &&
      `/orgs/${remote.project.owner}/projectsV2/${remote.project.number}`;
    if (pathname === projectPath)
      return Response.json({
        number: remote.project.number,
        title: remote.project.title,
        state: "open",
      });
    if (projectPath && pathname === projectPath + "/items") {
      const membership = (id) => ({
        content_type: "Issue",
        content: {
          id,
          repository_url: `https://api.github.com${repositoryPath}`,
        },
      });
      if (options.method === "GET")
        return Response.json([...projectMembers].map(membership));
      assert.equal(body.type, "Issue");
      assert.ok(issues.some(({ id }) => id === body.id));
      projectMembers.add(body.id);
      placementWrites.push("add to Project " + body.id);
      return Response.json(membership(body.id), { status: 201 });
    }
    if (pathname.endsWith("/issues") && options.method === "GET") {
      assert.equal(searchParams.get("state"), "all");
      const start = (Number(searchParams.get("page")) - 1) * 100;
      return Response.json(issues.slice(start, start + 100));
    }
    if (pathname.endsWith("/issues") && options.method === "POST") {
      assert.equal(body.milestone, milestoneNumber);
      assert.ok(remote.milestoneExists);
      assert.deepEqual(body.labels, remote.labels);
      const issue = {
        ...body,
        number: 200 + created.length,
        id: 1200 + created.length,
        milestone,
        labels: body.labels.map((name) => ({ name })),
        type: body.type ? { name: body.type } : null,
      };
      issues.push(issue);
      created.push(issue);
      return Response.json(issue, { status: 201 });
    }
    if (pathname.endsWith("/42/comments")) {
      assert.equal(options.method, "GET");
      return Response.json([
        { user: { login: "reviewer" }, body: "Existing review comment." },
      ]);
    }
    const labelsRoute = pathname.match(/\/issues\/(\d+)\/labels$/);
    if (labelsRoute) {
      assert.equal(options.method, "POST");
      const issue = issues.find(
        (entry) => entry.number === Number(labelsRoute[1]),
      );
      issue.labels = [
        ...(issue.labels ?? []),
        ...body.labels.map((name) => ({ name })),
      ];
      placementWrites.push("add label " + issue.number);
      return Response.json(issue.labels);
    }
    const hierarchyRoute = pathname.match(
      /\/issues\/(\d+)\/(parent|sub_issues)$/,
    );
    if (hierarchyRoute) {
      const [, numberText, operation] = hierarchyRoute;
      const number = Number(numberText);
      if (operation === "parent") {
        assert.equal(options.method, "GET");
        const parent = parentByChild.get(number);
        return parent
          ? Response.json(parent)
          : new Response(null, { status: 404 });
      }
      assert.equal(options.method, "POST");
      assert.equal(body.replace_parent, false);
      const parent = issues.find((entry) => entry.number === number);
      const child = issues.find((entry) => entry.id === body.sub_issue_id);
      assert.ok(parent && child);
      assert.equal(parentByChild.has(child.number), false);
      parentByChild.set(child.number, parent);
      attached.push([parent.number, child.number]);
      return Response.json(child, { status: 201 });
    }
    const number = Number(pathname.match(/\/issues\/(\d+)$/)?.[1]);
    if (number) {
      const issue = issues.find((entry) => entry.number === number);
      if (options.method === "PATCH") {
        if (body.milestone) {
          assert.deepEqual(body, { milestone: milestoneNumber });
          issue.milestone = milestone;
          placementWrites.push("assign milestone " + number);
        } else {
          assert.deepEqual(Object.keys(body), ["body"]);
          issue.body = body.body;
          updated.push(number);
        }
      }
      return Response.json(issue);
    }
    if (pathname === repositoryPath) {
      return Response.json({ permissions: { push: true } });
    }
    assert.fail("Unexpected request: " + options.method + " " + pathname);
  }

  const run = (
    mode = "preview",
    expectedPlan,
    previewFile,
    configOverrides,
    version,
  ) =>
    sync({
      mode,
      configJson: JSON.stringify({ ...config, ...configOverrides }),
      version,
      adoToken: "fixture-pat",
      githubToken: mode === "apply" ? "fixture-github-token" : undefined,
      expectedPlan,
      previewFile,
      fetcher,
      report: (line) => reports.push(line),
    });
  return {
    run,
    issues,
    created,
    updated,
    attached,
    parentByChild,
    projectMembers,
    placementWrites,
    reports,
    config,
    milestone,
    items,
    remote,
  };
}

test("preview reports a closed reuse, an untagged creation and an unresolved manual issue", async () => {
  const { run, issues, reports, created, updated, milestone } = fixture();
  issues.push({
    number: 45,
    state: "closed",
    title: "Unresolved issue",
    milestone,
  });
  await run();
  assert.ok(
    reports.some((line) => line.includes("LINK ADO 100002 → GitHub #42")),
  );
  assert.ok(
    reports.some((line) =>
      line.includes("CREATE ADO 100003 → Untagged new story"),
    ),
  );
  assert.ok(reports.some((line) => line.includes("RECONCILE GitHub #45")));
  assert.ok(reports.some((line) => line.includes("To create: 1")));
  assert.deepEqual(created, []);
  assert.deepEqual(updated, []);
});

test("exports a private report with before and after text, metadata and discussion without writes", async (t) => {
  const { run, issues, created, updated, attached } = fixture();
  const dir = mkdtempSync(join(tmpdir(), "codereview-preview-"));
  const path = join(dir, "preview.html");
  t.after(() => {
    rmSync(path, { force: true });
    rmdirSync(dir);
  });
  issues[0].body =
    "Full original description.\n\n<script>This must stay as text.</script>";
  issues[0].labels = [{ name: "cmf-codereview" }];
  issues[0].comments = 1;
  const plan = await run("preview", undefined, path);
  const html = readFileSync(path, "utf8");
  assert.equal(plan.toLink, 1);
  assert.match(html, /Current description/);
  assert.match(html, /Proposed description/);
  assert.match(html, /Full original description/);
  assert.match(html, /&lt;script&gt;This must stay as text\.&lt;\/script&gt;/);
  assert.doesNotMatch(html, /<script>/);
  assert.match(html, /Azure DevOps Work Item: 100002/);
  assert.match(html, /<dt>Issue type<\/dt><dd>No type<\/dd>/);
  assert.match(html, /<dt>Issue type<\/dt><dd>Task<\/dd>/);
  assert.match(
    html,
    /<dt>Parent in plan<\/dt><dd>GitHub #42 \(ADO 100002\)<\/dd>/,
  );
  assert.match(html, /cmf-codereview/);
  assert.match(html, /Existing review comment\./);
  assert.deepEqual([created, updated, attached], [[], [], []]);
});

test("apply requires reconciliation before creating and accepts an explicit GitHub-only issue", async () => {
  const { run, config, issues, created, updated, milestone } = fixture();
  issues.push({ number: 45, state: "open", milestone });
  await assert.rejects(run("apply"), /Reconcile the remaining GitHub issues/);
  assert.deepEqual(created, []);
  assert.deepEqual(updated, []);
  config.githubOnlyIssues.push(45);
  await run("apply");
  assert.equal(created.length, 1);
});

test("apply uses opaque markers and reuses a created issue after it is closed and moved", async () => {
  const { run, issues, created, config } = fixture();
  issues.unshift(
    ...Array.from({ length: 100 }, (_, index) => ({ number: 500 + index })),
  );
  await run("apply");
  assert.deepEqual(
    created.map(({ title }) => title),
    ["Untagged new story"],
  );
  assert.match(
    created[0].body,
    /codereview-ado-sync:[a-f0-9]{16}:[a-f0-9]{64}/,
  );
  assert.match(created[0].body, /^Azure DevOps Work Item: 100003$/m);
  assert.doesNotMatch(
    created[0].body,
    /dev\.azure\.com|private-example|Private Project|fixture-pat/i,
  );
  created[0].milestone = null;
  created[0].state = "closed";
  await run("apply");
  assert.equal(created.length, 1);
  config.identityKey = "cd".repeat(32);
  await assert.rejects(run("apply"), /markers use a different key/);
  assert.equal(created.length, 1);
});

test("a later release can start with empty reconciliation lists", async () => {
  const { run, config, issues, created, reports } = fixture("1.4.0", 7);
  config.existingIssues = {};
  issues.splice(0, 1);
  const plan = await run();
  assert.ok(
    reports.some(
      (line) =>
        line.startsWith("CREATE ADO 100002") && line.includes("Type: Feature"),
    ),
  );
  assert.ok(
    reports.some(
      (line) =>
        line.startsWith("CREATE ADO 100003") && line.includes("Type: Task"),
    ),
  );
  await run("apply", plan.planId);
  assert.deepEqual(
    created.map(({ title, milestone, type }) => [
      title,
      milestone.number,
      type?.name,
    ]),
    [
      ["Renamed existing feature", 7, "Feature"],
      ["Untagged new story", 7, "Task"],
    ],
  );
});

test("one JSON can select an independently named Epic and milestone with its own destination", async () => {
  const { run, remote, config, milestone, items, created, attached, reports } =
    fixture("0.2.0", 4);
  const settings = {
    name: "Example Audit",
    azureDevOps: {
      organization: "example-source",
      project: "Private Project",
      epicTitlePrefix: "Example Audit v{version}",
    },
    github: {
      repository: "example-company/example-repo",
      labels: ["audit", "telemetry"],
      project: { owner: "example-company", number: 10, title: "Audit Board" },
      milestoneTitle: "Example Audit v{version}",
    },
  };
  Object.assign(remote, {
    repository: settings.github.repository,
    labels: settings.github.labels,
    project: settings.github.project,
  });
  const expectedEpicTitle = "Telemetry Epic - 0.0.1";
  milestone.title = "Example Audit v0.2.0";
  items[0].fields["System.Title"] = expectedEpicTitle;
  settings.releases = {
    "0.2.0": {
      adoEpicId: config.adoEpicId,
      githubMilestoneNumber: config.githubMilestoneNumber,
      existingIssues: config.existingIssues,
      githubOnlyIssues: [],
      expectedEpicTitle,
    },
  };
  const plan = await run("preview", undefined, undefined, settings);
  assert.equal(plan.toCreate, 1);
  assert.equal(plan.toAttach, 1);
  assert.ok(
    reports.some((line) =>
      line.includes("ADO Epic #100001 | Telemetry Epic - 0.0.1"),
    ),
  );
  assert.ok(
    reports.some((line) =>
      line.startsWith("Destination: example-company/example-repo"),
    ),
  );
  assert.ok(
    reports.some((line) =>
      line.includes("ADD TO PROJECT new issue for ADO 100003 → Audit Board"),
    ),
  );
  assert.deepEqual(created, []);

  await run("apply", plan.planId, undefined, settings);
  assert.deepEqual(
    created[0].labels.map(({ name }) => name),
    ["audit", "telemetry"],
  );
  assert.equal(created[0].type.name, "Task");
  assert.deepEqual(attached, [[42, 200]]);
});

test("a missing destination cannot fall back to another project", async () => {
  const { run, config } = fixture();
  delete config.github;
  await assert.rejects(run(), /config must specify.*GitHub repository/);
});

test("an invalid config names the field to fix", async () => {
  const { run, config } = fixture();
  delete config.azureDevOps;
  await assert.rejects(run(), /azureDevOps\.organization/);
  config.azureDevOps = {
    organization: "private-example",
    project: "Private Project",
    epicTitlePrefix: "x",
  };
  config.identityKey = "not-a-key";
  await assert.rejects(run(), /identityKey as a 64-digit hexadecimal key/);
  config.identityKey = "ab".repeat(32);
  delete config.existingIssues;
  await assert.rejects(run(), /existingIssues as an object/);
});

test("a project JSON selects the matching release and leaves other mappings out of the plan", async () => {
  const { run, config } = fixture();
  const releases = {
    "1.3.0": {
      adoEpicId: config.adoEpicId,
      githubMilestoneNumber: config.githubMilestoneNumber,
      existingIssues: config.existingIssues,
      githubOnlyIssues: [],
    },
    "1.4.0": {
      adoEpicId: 999999,
      githubMilestoneNumber: 7,
      existingIssues: { 999998: 999 },
      githubOnlyIssues: [],
    },
  };
  const grouped = {
    version: undefined,
    adoEpicId: undefined,
    githubMilestoneNumber: undefined,
    existingIssues: undefined,
    githubOnlyIssues: undefined,
    releases,
  };

  await assert.rejects(
    run("preview", undefined, undefined, grouped),
    /Available versions: 1\.3\.0, 1\.4\.0/,
  );
  await assert.rejects(
    run("preview", undefined, undefined, grouped, "2.0.0"),
    /Available versions/,
  );
  const selected = await run("preview", undefined, undefined, grouped, "1.3.0");
  assert.equal(selected.toLink, 1);
  assert.equal(selected.toCreate, 1);
  const single = { ...grouped, releases: { "1.3.0": releases["1.3.0"] } };
  const automatic = await run("preview", undefined, undefined, single);
  assert.equal(automatic.planId, selected.planId);
});

test("the plan covers a different repository even when there are no labels or Project", async () => {
  const { run, remote, config, items, milestone, placementWrites, created } =
    fixture("1.2.3", 3);
  const profile = {
    name: "Example Plugin",
    azureDevOps: {
      organization: "example-source",
      project: "Private Project",
      epicTitlePrefix: "Example Plugin {version}",
    },
    github: {
      repository: "example-company/first",
      labels: [],
      project: null,
      milestoneTitle: "Example Plugin {version}",
    },
  };
  Object.assign(remote, {
    repository: profile.github.repository,
    labels: [],
    project: null,
  });
  items[0].fields["System.Title"] = "Example Plugin 1.2.3 - Release scope";
  delete config.githubMilestoneNumber;
  milestone.title = "Example Plugin 1.2.3";
  const reviewed = await run("preview", undefined, undefined, profile);
  assert.equal(reviewed.toPlace, 0);
  remote.repository = profile.github.repository = "example-company/second";
  await assert.rejects(
    run("apply", reviewed.planId, undefined, profile),
    /plan changed/,
  );
  assert.deepEqual([placementWrites, created], [[], []]);
});

test("a signed issue from another ADO organization does not claim the same numeric ID", async () => {
  const first = fixture("1.3.0", 3);
  await first.run("apply");

  const second = fixture("1.4.0", 7);
  const profile = {
    name: "Example Audit",
    azureDevOps: {
      organization: "another-source",
      project: "Private Project",
      epicTitlePrefix: "Example Audit {version}",
    },
    github: {
      repository: second.remote.repository,
      labels: [],
      project: null,
      milestoneTitle: "Example Audit {version}",
    },
  };
  second.remote.labels = [];
  second.remote.project = null;
  second.milestone.title = second.items[0].fields["System.Title"] =
    "Example Audit 1.4.0";
  second.issues.push(first.created[0]);
  const plan = await second.run("preview", undefined, undefined, profile);
  assert.equal(plan.toCreate, 1);
  assert.deepEqual(plan.unresolved, []);
});

test("skips Removed work items and creates a Closed ADO bug with the Bug type", async () => {
  const { run, items, updated, created, reports } = fixture();
  items[1].fields["System.State"] = "Removed";
  items[2].fields["System.State"] = "Removed";
  Object.assign(items[3].fields, {
    "System.WorkItemType": "Bug",
    "System.State": "Closed",
    "System.Title": "A completed bug",
  });
  const plan = await run();
  assert.equal(plan.toCreate, 1);
  assert.equal(plan.toLink, 0);
  assert.ok(reports.includes("SKIP ADO 100002 | State: Removed"));
  assert.ok(reports.includes("SKIP ADO 100003 | State: Removed"));
  assert.ok(
    reports.some(
      (line) =>
        line.startsWith("CREATE ADO 100004") && line.includes("Type: Bug"),
    ),
  );
  await run("apply", plan.planId);
  assert.deepEqual(
    created.map(({ title, type }) => [title, type?.name]),
    [["A completed bug", "Bug"]],
  );
  assert.deepEqual(updated, []);
});

test("GitHub errors show the operation and validation details with credentials and links redacted", async () => {
  const { run, remote } = fixture();
  remote.failure = {
    path: "/projectsV2/9",
    status: 422,
    payload: {
      message:
        "Validation failed for fixture-github-token at https://private.example/internal",
      errors: [{ field: "title", code: "invalid" }],
    },
  };
  await assert.rejects(run("apply"), (error) => {
    assert.match(
      error.message,
      /GitHub Projects GET \/orgs\/criticalmanufacturing\/projectsV2\/9 failed \(HTTP 422\)/,
    );
    assert.match(
      error.message,
      /Validation failed for \[redacted\] at \[URL\].*title: invalid/,
    );
    assert.doesNotMatch(error.message, /fixture-github-token|private\.example/);
    return true;
  });
});

test("ADO errors show a safe error type without revealing the organization, project or PAT", async () => {
  const { run, remote } = fixture();
  remote.failure = {
    path: "/workitemsbatch",
    status: 403,
    payload: {
      message:
        "Private Project at https://dev.azure.com/private-example with fixture-pat",
      typeKey: "AccessDeniedException",
    },
  };
  await assert.rejects(run(), (error) => {
    assert.match(
      error.message,
      /Azure DevOps POST workitemsbatch failed \(HTTP 403\).*AccessDeniedException/,
    );
    assert.doesNotMatch(
      error.message,
      /private-example|Private Project|fixture-pat|dev\.azure\.com/,
    );
    return true;
  });
});

test("rate-limit errors display Retry-After guidance", async () => {
  const { run, remote } = fixture();
  remote.failure = {
    path: "/projectsV2/9",
    status: 429,
    headers: { "Retry-After": "12" },
    payload: { message: "Rate limited" },
  };
  await assert.rejects(run(), /HTTP 429.*Retry after 12 seconds/);
});

test("the lock is recovered from a terminated process and preserves a live owner", (t) => {
  const dir = mkdtempSync(join(tmpdir(), "codereview-lock-"));
  const path = join(dir, "apply.lock");
  t.after(() => rmdirSync(dir));
  const script = `import { acquireApplyLock } from ${JSON.stringify(new URL("./sync-ado-issues-lock.mjs", import.meta.url).href)};
    acquireApplyLock(process.argv[1]);`;
  const child = spawnSync(
    process.execPath,
    ["--input-type=module", "-e", script, path],
    { encoding: "utf8" },
  );
  assert.equal(child.status, 0, child.stderr);

  const release = acquireApplyLock(path);
  assert.throws(
    () => acquireApplyLock(path),
    (error) =>
      error.message.includes(path) &&
      error.message.includes("PID " + process.pid),
  );
  release();
  acquireApplyLock(path)();
  writeFileSync(path, "", { flag: "wx" });
  try {
    assert.throws(
      () => acquireApplyLock(path),
      /Cannot verify the owner of the old apply lock/,
    );
    assert.equal(readFileSync(path, "utf8"), "");
  } finally {
    rmSync(path);
  }
});

test("previews a missing milestone and fills placement for an existing issue and a new issue", async () => {
  const {
    run,
    config,
    remote,
    issues,
    created,
    projectMembers,
    placementWrites,
    reports,
  } = fixture("1.4.0", 7);
  delete config.githubMilestoneNumber;
  remote.milestoneExists = false;
  issues[0].milestone = null;
  issues[0].labels = [{ name: "keep-this" }];
  projectMembers.clear();

  const plan = await run();
  assert.equal(plan.createMilestone, true);
  assert.equal(plan.toPlace, 2);
  assert.ok(reports.includes("CREATE MILESTONE cmf-codereview 1.4.0"));
  assert.ok(reports.includes("ADD LABEL GitHub #42 → cmf-codereview"));
  assert.ok(
    reports.includes("ADD TO PROJECT new issue for ADO 100003 → Code Reviewer"),
  );
  assert.deepEqual(placementWrites, []);

  await run("apply", plan.planId);
  assert.equal(placementWrites[0], "create milestone");
  assert.equal(issues[0].milestone.number, 7);
  assert.deepEqual(
    issues[0].labels.map(({ name }) => name),
    ["keep-this", "cmf-codereview"],
  );
  assert.equal(created[0].milestone.number, 7);
  assert.deepEqual(created[0].labels, [{ name: "cmf-codereview" }]);
  assert.deepEqual([...projectMembers], [1042, 1200]);
  const repeat = await run();
  assert.equal(repeat.createMilestone, false);
  assert.equal(repeat.toPlace, 0);
  assert.equal(repeat.toCreate, 0);
});

test("a different milestone on a mapped issue blocks writes instead of moving it", async () => {
  const { run, issues, created, updated, placementWrites } = fixture();
  issues[0].milestone = { number: 12, title: "Another release", state: "open" };
  const plan = await run();
  assert.equal(plan.milestoneConflicts, 1);
  await assert.rejects(
    run("apply", plan.planId),
    /Resolve the GitHub milestone conflicts/,
  );
  assert.deepEqual([created, updated, placementWrites], [[], [], []]);
});

test("apply requires a new preview if the proposed public content changes", async () => {
  const { run, items, created } = fixture();
  const reviewed = await run();
  items[2].fields["System.Title"] = "Changed story title";
  await assert.rejects(run("apply", reviewed.planId), /plan changed/);
  assert.deepEqual(created, []);

  const updated = await run();
  await run("apply", updated.planId);
  assert.deepEqual(
    created.map(({ title }) => title),
    ["Changed story title"],
  );
});

test("links an existing issue without changing its description text, state or milestone", async () => {
  const { run, config, created, updated, issues, items, milestone } = fixture();
  items[2].fields["System.WorkItemType"] = "Test Case";
  const existing = issues[0];
  const originalBody = existing.body;
  const plan = await run();
  assert.equal(plan.toLink, 1);
  assert.equal(plan.toCreate, 0);

  await run("apply", plan.planId);
  assert.ok(existing.body.startsWith(originalBody));
  assert.match(existing.body, /^Azure DevOps Work Item: 100002$/m);
  assert.equal(existing.state, "closed");
  assert.equal(existing.milestone, milestone);

  config.existingIssues = {};
  const next = await run();
  assert.equal(next.toLink, 0);
  assert.deepEqual(next.unresolved, []);
  await run("apply", next.planId);
  assert.deepEqual(updated, [42]);
  assert.deepEqual(created, []);
});

test("changed descriptions and conflicting public IDs prevent an update", async () => {
  const { run, issues, created, updated } = fixture();
  const plan = await run();
  issues[0].body = "Updated by a maintainer.";
  await assert.rejects(run("apply", plan.planId), /plan changed/);
  issues[0].body += "\r\nAzure DevOps Work Item: 12345\r\n";
  await assert.rejects(run("apply"), /conflicting Azure DevOps work item ID/);
  assert.deepEqual(created, []);
  assert.deepEqual(updated, []);
});

test("a public ID without a verified mapping blocks a duplicate until reconciled", async () => {
  const { run, config, issues, updated } = fixture();
  issues.push({ number: 81, id: 1081, body: "Azure DevOps Work Item: 100003" });
  const plan = await run();
  assert.deepEqual(plan.unresolved, [81]);
  assert.equal(plan.toCreate, 0);
  await assert.rejects(run("apply"), /Reconcile the remaining GitHub issues/);
  config.existingIssues[100003] = 81;
  const reviewed = await run();
  await run("apply", reviewed.planId);
  assert.deepEqual(updated, [42, 81]);
  assert.equal(
    issues.at(-1).body.match(/Azure DevOps Work Item: 100003/g).length,
    1,
  );
});

test("creates an explicitly included Epic and its descendants in parent-first order and keeps the relationships on retry", async () => {
  const { run, config, issues, items, created, attached, reports } = fixture();
  config.existingIssues = {};
  issues.shift();
  config.includeEpic = true;
  const plan = await run();
  assert.equal(plan.toAttach, 2);
  assert.ok(
    reports.some(
      (line) =>
        line ===
        "ADD SUB-ISSUE new issue for ADO 100001 → new issue for ADO 100002",
    ),
  );
  assert.deepEqual(created, []);
  assert.deepEqual(attached, []);

  await run("apply", plan.planId);
  assert.deepEqual(
    created.map(({ title }) => title),
    [
      "cmf-codereview v1.3.0 - Example",
      "Renamed existing feature",
      "Untagged new story",
    ],
  );
  assert.deepEqual(attached, [
    [200, 201],
    [201, 202],
  ]);
  const next = await run();
  assert.equal(next.toAttach, 0);
  assert.ok(
    reports.some(
      (line) => line === "KEEP SUB-ISSUE #201 (ADO 100002) → #202 (ADO 100003)",
    ),
  );
  await run("apply", next.planId);
  assert.deepEqual(attached, [
    [200, 201],
    [201, 202],
  ]);
});

test("previews and adds a missing relationship between two existing issues", async () => {
  const { run, config, issues, created, attached, reports } = fixture();
  config.existingIssues[100003] = 81;
  issues.push({ number: 81, id: 1081 });
  const plan = await run();
  assert.equal(plan.toCreate, 0);
  assert.equal(plan.toAttach, 1);
  assert.ok(
    reports.some(
      (line) => line === "ADD SUB-ISSUE #42 (ADO 100002) → #81 (ADO 100003)",
    ),
  );
  assert.deepEqual(attached, []);
  await run("apply", plan.planId);
  assert.deepEqual(created, []);
  assert.deepEqual(attached, [[42, 81]]);
});

test("reports a different existing parent and blocks all writes", async () => {
  const {
    run,
    config,
    issues,
    parentByChild,
    created,
    updated,
    attached,
    reports,
  } = fixture();
  config.existingIssues[100003] = 81;
  issues.push({ number: 81, id: 1081 });
  parentByChild.set(81, { number: 99, id: 1099 });
  const plan = await run();
  assert.equal(plan.hierarchyConflicts, 1);
  assert.ok(
    reports.some(
      (line) =>
        line.startsWith("HIERARCHY CONFLICT #81") &&
        line.includes("parent #99"),
    ),
  );
  await assert.rejects(
    run("apply", plan.planId),
    /Resolve the GitHub hierarchy conflicts/,
  );
  assert.deepEqual([created, updated, attached], [[], [], []]);
});

test("reports an unsupported intermediate parent and does not create its child as a top-level issue", async () => {
  const { run, config, issues, items, created, attached, reports } = fixture();
  config.existingIssues = {};
  issues.shift();
  items[1].fields["System.WorkItemType"] = "Test Case";
  const plan = await run();
  assert.equal(plan.hierarchyConflicts, 1);
  assert.ok(
    reports.some((line) => line.includes("ADO parent 100002 must be mapped")),
  );
  await assert.rejects(
    run("apply", plan.planId),
    /Resolve the GitHub hierarchy conflicts/,
  );
  assert.deepEqual([created, attached], [[], []]);
});

test("apply rejects the wrong milestone, a mismatched Epic or an incomplete batch", async () => {
  const { run, milestone, items, created } = fixture();
  milestone.state = "closed";
  await assert.rejects(run("apply"), /Expected one open GitHub milestone/);
  milestone.state = "open";
  items[0].fields["System.Title"] = "cmf-codereview v1.4.0";
  await assert.rejects(run("apply"), /Epic does not match/);
  items.pop();
  items.pop();
  await assert.rejects(run("apply"), /incomplete work item batch/);
  assert.deepEqual(created, []);
});
