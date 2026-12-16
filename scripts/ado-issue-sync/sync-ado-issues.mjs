import { createHash, createHmac } from "node:crypto";
import { readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { pathToFileURL } from "node:url";
import { parseArgs } from "node:util";
import {
  privateReportPath,
  writePreviewReport,
} from "./sync-ado-issues-preview.mjs";
import { acquireApplyLock } from "./sync-ado-issues-lock.mjs";

const githubIssueTypes = new Map([
  ["Feature", "Feature"],
  ["User Story", "Task"],
  ["Bug", "Bug"],
]);
const eligibleTypes = new Set([
  "Feature",
  "User Story",
  "Task",
  "Bug",
  "Issue",
]);
const markerPattern =
  /^<!-- codereview-ado-sync:([0-9a-f]{16}):([0-9a-f]{64}) -->\r?$/gm;
const workItemPattern = /^Azure DevOps Work Item: ([1-9]\d*)[ \t]*\r?$/gm;
const positiveId = (id) => Number.isSafeInteger(id) && id > 0;

class SyncError extends Error {}

function requireCondition(condition, message) {
  if (!condition) throw new SyncError(message);
}

const isText = (value) =>
  typeof value === "string" &&
  value.trim().length > 0 &&
  terminalText(value) === value;
const isOwner = (value) =>
  typeof value === "string" && /^[a-z0-9-]+$/i.test(value);

function readConfig(value, requestedVersion) {
  let document;
  try {
    document = JSON.parse(value);
  } catch {
    throw new SyncError("The private config file must contain valid JSON.");
  }
  const release = selectRelease(document, requestedVersion);
  const source = release.azureDevOps;
  const target = release.github;
  const project = target?.project;
  const milestoneTitle = release.githubMilestoneTitle ?? target?.milestoneTitle;
  // Name the first invalid field so a hand-edited JSON can be fixed directly.
  const fields = [
    [isText(release.name), "a display name in name"],
    [
      typeof target?.repository === "string" &&
        /^[a-z0-9-]+\/[a-z0-9._-]+$/i.test(target.repository) &&
        !/\/(?:\.|\.\.)$/.test(target.repository),
      "a GitHub repository in github.repository (owner/repo)",
    ],
    [
      Array.isArray(target?.labels) &&
        target.labels.every(isText) &&
        new Set(target.labels).size === target.labels.length,
      "github.labels as an array of unique label names ([] for none)",
    ],
    [
      project === null ||
        (isOwner(project?.owner) &&
          positiveId(project.number) &&
          isText(project.title)),
      "github.project with an organization owner, number and title, or null",
    ],
    [
      target?.authenticatedPreview === undefined ||
        typeof target.authenticatedPreview === "boolean",
      "github.authenticatedPreview as true or false",
    ],
    [
      isText(milestoneTitle),
      "a milestone title in github.milestoneTitle or githubMilestoneTitle",
    ],
    [
      isOwner(source?.organization),
      "the Azure DevOps organization name in azureDevOps.organization",
    ],
    [
      isText(source?.project),
      "the Azure DevOps project name in azureDevOps.project",
    ],
    [
      (source?.epicTitlePrefix === undefined ||
        isText(source.epicTitlePrefix)) &&
        (release.expectedEpicTitle === undefined ||
          isText(release.expectedEpicTitle)) &&
        (isText(source?.epicTitlePrefix) || isText(release.expectedEpicTitle)),
      "azureDevOps.epicTitlePrefix or expectedEpicTitle",
    ],
    [positiveId(release.adoEpicId), "a positive adoEpicId for the release"],
    [
      typeof release.version === "string" &&
        /^\d+\.\d+\.\d+$/.test(release.version),
      "the release version in X.Y.Z format",
    ],
    [
      release.githubMilestoneNumber == null ||
        positiveId(release.githubMilestoneNumber),
      "githubMilestoneNumber as a positive number or null",
    ],
    [
      release.includeEpic === undefined ||
        typeof release.includeEpic === "boolean",
      "includeEpic as true or false",
    ],
    [
      typeof release.identityKey === "string" &&
        /^[0-9a-f]{64}$/i.test(release.identityKey),
      "identityKey as a 64-digit hexadecimal key",
    ],
    [
      release.existingIssues !== null &&
        typeof release.existingIssues === "object" &&
        !Array.isArray(release.existingIssues),
      "existingIssues as an object ({} for none)",
    ],
    [
      Array.isArray(release.githubOnlyIssues),
      "githubOnlyIssues as an array ([] for none)",
    ],
  ];
  for (const [valid, description] of fields) {
    requireCondition(valid, `The config must specify ${description}.`);
  }
  const config = {
    ...release,
    organization: source.organization,
    project: source.project,
    githubRepository: target.repository.toLowerCase(),
    githubLabels: target.labels,
    githubProject: project,
    epicTitlePrefix: source.epicTitlePrefix,
    milestoneTitle,
  };

  const entries = Object.entries(config.existingIssues);
  requireCondition(
    entries.every(
      ([id, issue]) =>
        /^[1-9]\d*$/.test(id) && positiveId(Number(id)) && positiveId(issue),
    ) && config.githubOnlyIssues.every(positiveId),
    "Reconciliation entries must contain positive integer IDs.",
  );
  const issueNumbers = [
    ...entries.map(([, issue]) => issue),
    ...config.githubOnlyIssues,
  ];
  requireCondition(
    new Set(issueNumbers).size === issueNumbers.length,
    "A GitHub issue is listed more than once in the reconciliation configuration.",
  );
  config.milestoneTitle = config.milestoneTitle.replaceAll(
    "{version}",
    config.version,
  );
  return config;
}

function selectRelease(document, requestedVersion) {
  const isObject = (value) =>
    value !== null && typeof value === "object" && !Array.isArray(value);
  requireCondition(
    isObject(document),
    "The private JSON must contain a configuration object.",
  );
  const { releases, ...shared } = document;
  if (releases === undefined) {
    requireCondition(
      requestedVersion === undefined || requestedVersion === shared.version,
      "The requested version does not match the release in the configuration.",
    );
    return shared;
  }

  requireCondition(
    isObject(releases),
    "Set releases to an object keyed by version.",
  );
  const versions = Object.keys(releases);
  requireCondition(
    versions.length &&
      versions.every(
        (version) =>
          /^\d+\.\d+\.\d+$/.test(version) && isObject(releases[version]),
      ),
    "Set at least one release object with a version in X.Y.Z format.",
  );
  const version =
    requestedVersion ?? (versions.length === 1 ? versions[0] : undefined);
  requireCondition(
    Object.hasOwn(releases, version),
    `Select a release with --version. Available versions: ${versions.join(", ")}.`,
  );
  return { ...shared, ...releases[version], version };
}

async function request(
  fetcher,
  service,
  url,
  headers,
  body,
  {
    method = body === undefined ? "GET" : "POST",
    allowNotFound = false,
    allowNotModified = false,
    onResponse,
  } = {},
) {
  const isAdo = service === "Azure DevOps";
  const pathname = new URL(url).pathname;
  const operation = `${service} ${method} ${isAdo ? pathname.split("/").at(-1) : pathname}`;
  let response;
  try {
    response = await fetcher(url, {
      method,
      headers: {
        ...headers,
        ...(body === undefined ? {} : { "Content-Type": "application/json" }),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
      redirect: "error",
      signal: AbortSignal.timeout(30_000),
    });
  } catch (error) {
    const reason =
      error?.name === "TimeoutError"
        ? "timed out"
        : "failed before receiving a response";
    throw new SyncError(
      `${operation} ${reason}. Check connectivity and run preview again.`,
    );
  }
  if (allowNotFound && response.status === 404) return null;
  if (allowNotModified && response.status === 304) return null;
  if (!response.ok) {
    const payload = await response.json().catch(() => null);
    // Azure DevOps messages can include private organization, project and work item data.
    const details = isAdo
      ? typeof payload?.typeKey === "string" &&
        /^[a-z][a-z0-9_]{0,99}$/i.test(payload.typeKey)
        ? [payload.typeKey]
        : []
      : [
          payload?.message,
          ...(Array.isArray(payload?.errors)
            ? payload.errors
                .slice(0, 3)
                .map(
                  (error) =>
                    error?.message ??
                    [error?.field, error?.code].filter(Boolean).join(": "),
                )
            : []),
        ];
    const credential = headers.Authorization?.split(" ")[1];
    const diagnostic = details
      .filter((detail) => typeof detail === "string" && detail.trim())
      .map((detail) => {
        const redacted = credential
          ? detail.replaceAll(credential, "[redacted]")
          : detail;
        return terminalText(redacted.replace(/https?:\/\/[^\s<>]+/gi, "[URL]"))
          .trim()
          .slice(0, 240);
      })
      .join(" | ");
    const retryAfter = response.headers.get("retry-after");
    let hint = "";
    if (
      response.status === 429 ||
      retryAfter ||
      response.headers.get("x-ratelimit-remaining") === "0"
    ) {
      hint =
        retryAfter && /^\d+$/.test(retryAfter)
          ? ` Retry after ${retryAfter} seconds, starting with a new preview.`
          : " Rate limit reached. Wait before running preview again.";
    } else if ([401, 403, 404].includes(response.status)) {
      hint =
        " Check that the resource exists and that the token has the required access.";
    }
    throw new SyncError(
      `${operation} failed (HTTP ${response.status}).${diagnostic ? " " + diagnostic : ""}${hint}`,
    );
  }
  onResponse?.(response);
  try {
    return await response.json();
  } catch {
    throw new SyncError(`${operation} returned invalid JSON.`);
  }
}

async function findMilestone(fetcher, base, headers, title, number) {
  let matches = [];
  if (number) {
    const milestone = await request(
      fetcher,
      "GitHub",
      `${base}/milestones/${number}`,
      headers,
      undefined,
      { allowNotFound: true },
    );
    if (milestone) matches.push(milestone);
  }
  if (!matches.length) {
    for (let page = 1; ; page++) {
      const batch = await request(
        fetcher,
        "GitHub",
        `${base}/milestones?state=all&per_page=100&page=${page}`,
        headers,
      );
      requireCondition(
        Array.isArray(batch),
        "GitHub returned an invalid milestone list.",
      );
      matches.push(...batch.filter((milestone) => milestone.title === title));
      if (batch.length < 100) break;
    }
  }
  if (!matches.length) return null;
  const [milestone] = matches;
  requireCondition(
    matches.length === 1 &&
      milestone.title === title &&
      milestone.state === "open" &&
      positiveId(milestone.number),
    `Expected one open GitHub milestone titled ${title}.`,
  );
  return milestone;
}

async function readPlacement(
  fetcher,
  base,
  headers,
  projectHeaders,
  config,
  projectUrl,
) {
  const [labels, project] = await Promise.all([
    Promise.all(
      config.githubLabels.map((label) =>
        request(
          fetcher,
          "GitHub",
          `${base}/labels/${encodeURIComponent(label)}`,
          headers,
        ),
      ),
    ),
    projectUrl
      ? request(fetcher, "GitHub Projects", projectUrl, projectHeaders)
      : null,
  ]);
  for (const [index, label] of labels.entries()) {
    requireCondition(
      label?.name === config.githubLabels[index],
      `Expected the existing ${config.githubLabels[index]} label.`,
    );
  }
  const members = new Set();
  if (!projectUrl) return members;
  const expected = config.githubProject;
  requireCondition(
    project?.number === expected.number &&
      project.title === expected.title &&
      project.state === "open",
    `Expected the open GitHub Project "${expected.title}" (#${expected.number}).`,
  );

  const cursors = new Set();
  let after;
  do {
    const query = new URLSearchParams({
      q: `repo:${config.githubRepository}`,
      per_page: "100",
    });
    if (after) query.set("after", after);
    let link;
    const batch = await request(
      fetcher,
      "GitHub Projects",
      `${projectUrl}/items?${query}`,
      projectHeaders,
      undefined,
      {
        onResponse: (response) => {
          link = response.headers.get("link");
        },
      },
    );
    requireCondition(
      Array.isArray(batch),
      "GitHub returned an invalid Project item list.",
    );
    for (const item of batch) {
      if (
        item.content_type === "Issue" &&
        item.content?.repository_url === base
      ) {
        requireCondition(
          positiveId(item.content.id),
          "GitHub returned an invalid Project issue ID.",
        );
        members.add(item.content.id);
      }
    }
    const next = link?.match(/<([^>]+)>;\s*rel="next"/)?.[1];
    after = next ? new URL(next).searchParams.get("after") : undefined;
    requireCondition(
      !next || (after && !cursors.has(after)),
      "GitHub returned invalid Project pagination.",
    );
    if (after) cursors.add(after);
  } while (after);
  return members;
}

async function readEpic(fetcher, config, pat) {
  const base = `https://dev.azure.com/${config.organization}/${encodeURIComponent(config.project)}/_apis/wit`;
  const headers = {
    Authorization: `Basic ${Buffer.from(`:${pat}`).toString("base64")}`,
  };
  const result = await request(
    fetcher,
    "Azure DevOps",
    `${base}/wiql?api-version=7.1`,
    headers,
    {
      query: `SELECT [System.Id] FROM WorkItemLinks
      WHERE [Source].[System.Id] = ${config.adoEpicId}
      AND [System.Links.LinkType] = 'System.LinkTypes.Hierarchy-Forward'
      MODE (Recursive)`,
    },
  );
  requireCondition(
    Array.isArray(result?.workItemRelations),
    "Azure DevOps did not return a hierarchy.",
  );
  const children = new Map();
  for (const link of result.workItemRelations) {
    if (link.rel !== "System.LinkTypes.Hierarchy-Forward") continue;
    requireCondition(
      positiveId(link.source?.id) && positiveId(link.target?.id),
      "Azure DevOps returned an invalid hierarchy link.",
    );
    const siblings = children.get(link.source.id) ?? [];
    siblings.push(link.target.id);
    children.set(link.source.id, siblings);
  }
  const ids = new Set([config.adoEpicId]);
  const parents = new Map();
  for (const parent of ids) {
    for (const child of children.get(parent) ?? []) {
      requireCondition(
        child !== parent &&
          child !== config.adoEpicId &&
          (!parents.has(child) || parents.get(child) === parent),
        `Azure DevOps work item ${child} has an invalid or conflicting parent.`,
      );
      parents.set(child, parent);
      ids.add(child);
    }
  }

  const items = new Map();
  const allIds = [...ids];
  for (let start = 0; start < allIds.length; start += 200) {
    const batch = allIds.slice(start, start + 200);
    const response = await request(
      fetcher,
      "Azure DevOps",
      `${base}/workitemsbatch?api-version=7.1`,
      headers,
      {
        ids: batch,
        fields: [
          "System.TeamProject",
          "System.WorkItemType",
          "System.Title",
          "System.State",
        ],
        ...(result.asOf ? { asOf: result.asOf } : {}),
        errorPolicy: "Fail",
      },
    );
    requireCondition(
      Array.isArray(response?.value) && response.value.length === batch.length,
      "Azure DevOps returned an incomplete work item batch.",
    );
    for (const item of response.value) {
      requireCondition(
        batch.includes(item.id) &&
          !items.has(item.id) &&
          item.fields?.["System.TeamProject"] === config.project &&
          typeof item.fields["System.WorkItemType"] === "string" &&
          typeof item.fields["System.State"] === "string",
        "Azure DevOps returned an unexpected work item.",
      );
      items.set(item.id, item.fields);
    }
  }
  const epic = items.get(config.adoEpicId);
  const title = epic?.["System.Title"];
  const prefix = config.epicTitlePrefix?.replaceAll(
    "{version}",
    config.version,
  );
  const matchesTitle =
    typeof title === "string" &&
    (config.expectedEpicTitle
      ? title === config.expectedEpicTitle
      : title === prefix || title.startsWith(prefix + " "));
  requireCondition(
    epic?.["System.WorkItemType"] === "Epic" && matchesTitle,
    "The configured Azure DevOps Epic does not match the expected release title.",
  );
  // Keep the traversal order so a new parent is created before its descendants.
  return { items: new Map(allIds.map((id) => [id, items.get(id)])), parents };
}

async function listIssues(fetcher, base, headers) {
  const issues = new Map();
  for (let page = 1; ; page++) {
    const batch = await request(
      fetcher,
      "GitHub",
      `${base}/issues?state=all&per_page=100&sort=created&direction=asc&page=${page}`,
      headers,
    );
    requireCondition(
      Array.isArray(batch),
      "GitHub returned an invalid issue list.",
    );
    for (const issue of batch) {
      if (issue.pull_request) continue;
      requireCondition(
        positiveId(issue.number) && !issues.has(issue.number),
        "The GitHub issue list changed during reconciliation. Run the command again.",
      );
      issues.set(issue.number, issue);
    }
    if (batch.length < 100) return issues;
  }
}

async function listComments(fetcher, base, headers, issue) {
  const comments = [];
  if (!issue.comments) return comments;
  for (let page = 1; ; page++) {
    const batch = await request(
      fetcher,
      "GitHub",
      `${base}/issues/${issue.number}/comments?per_page=100&page=${page}`,
      headers,
    );
    requireCondition(
      Array.isArray(batch),
      `GitHub returned invalid comments for issue #${issue.number}.`,
    );
    comments.push(...batch);
    if (batch.length < 100) return comments;
  }
}

function identity(config, id) {
  return createHmac("sha256", Buffer.from(config.identityKey, "hex"))
    .update(
      JSON.stringify([
        config.organization.toLowerCase(),
        config.project.toLowerCase(),
        id,
      ]),
    )
    .digest("hex");
}

const terminalText = (value) =>
  String(value ?? "").replace(/[\p{Cc}\p{Cf}]/gu, " ");

async function readGitHubParent(fetcher, base, headers, childNumber) {
  const parent = await request(
    fetcher,
    "GitHub",
    `${base}/issues/${childNumber}/parent`,
    headers,
    undefined,
    { allowNotFound: true },
  );
  requireCondition(
    parent === null || (positiveId(parent?.id) && positiveId(parent.number)),
    `GitHub returned an invalid parent for issue #${childNumber}.`,
  );
  return parent;
}

async function planHierarchy({
  fetcher,
  base,
  headers,
  targets,
  parents,
  epicId,
}) {
  const changes = [];
  const linked = [];
  const conflicts = [];
  for (const [childId, child] of targets) {
    const parentId = parents.get(childId);
    if (parentId === undefined) continue;
    const parent = targets.get(parentId);
    // The milestone is the release root unless the Epic itself is represented by an issue.
    if (parentId === epicId && !targets.has(parentId)) continue;
    const childLabel = child
      ? `#${child.number} (ADO ${childId})`
      : `new issue for ADO ${childId}`;
    if (!targets.has(parentId)) {
      conflicts.push(
        `${childLabel}: ADO parent ${parentId} must be mapped or eligible for creation.`,
      );
      continue;
    }
    requireCondition(
      (!child || positiveId(child.id)) && (!parent || positiveId(parent.id)),
      "GitHub did not return the IDs needed to plan the sub-issue link.",
    );
    const parentLabel = parent
      ? `#${parent.number} (ADO ${parentId})`
      : `new issue for ADO ${parentId}`;
    const edge = {
      parentId,
      childId,
      parentNumber: parent?.number ?? null,
      childNumber: child?.number ?? null,
    };
    const current = child
      ? await readGitHubParent(fetcher, base, headers, child.number)
      : null;
    if (current && current.id !== parent?.id) {
      conflicts.push(
        `${childLabel} already has GitHub parent #${current.number}; expected ${parentLabel}.`,
      );
    } else if (current) {
      linked.push(`${parentLabel} → ${childLabel}`);
    } else {
      changes.push({ ...edge, description: `${parentLabel} → ${childLabel}` });
    }
  }
  return { changes, linked, conflicts };
}

export async function sync({
  mode,
  configJson,
  version,
  adoToken,
  githubToken,
  expectedPlan,
  previewFile,
  fetcher = fetch,
  report: emit = () => {},
}) {
  requireCondition(
    mode === "preview" || mode === "apply",
    "Choose either preview or apply.",
  );
  const config = readConfig(configJson, version);
  const apply = mode === "apply";
  requireCondition(
    !apply || !previewFile,
    "An HTML report can only be generated in preview mode.",
  );
  const lines = [];
  const report = (line) => {
    if (previewFile) lines.push(line);
    emit(line);
  };
  requireCondition(
    adoToken,
    "Set ADO_WORK_ITEMS_PAT to an Azure DevOps token with Work Items (Read).",
  );
  requireCondition(!apply || githubToken, "Set GH_TOKEN before running apply.");
  const { milestoneTitle, githubRepository, githubLabels, githubProject } =
    config;
  const projectUrl =
    githubProject &&
    `https://api.github.com/orgs/${githubProject.owner}/projectsV2/${githubProject.number}`;
  const projectTitle = githubProject?.title;
  const base = `https://api.github.com/repos/${githubRepository}`;
  const headers = {
    Accept: "application/vnd.github+json",
    ...(githubToken && { Authorization: `Bearer ${githubToken}` }),
  };
  const projectHeaders = { ...headers, "X-GitHub-Api-Version": "2026-03-10" };
  const [milestone, { items, parents }, issues, projectMembers] =
    await Promise.all([
      findMilestone(
        fetcher,
        base,
        headers,
        milestoneTitle,
        config.githubMilestoneNumber,
      ),
      readEpic(fetcher, config, adoToken),
      listIssues(fetcher, base, headers),
      readPlacement(fetcher, base, headers, projectHeaders, config, projectUrl),
    ]);
  let milestoneNumber = milestone?.number;

  const known = new Map();
  const mappedByIssue = new Map();
  const githubOnly = new Set(config.githubOnlyIssues);
  const classified = new Set(githubOnly);
  const signedIssues = new Set();
  const publicIds = new Map();
  const keyId = createHmac("sha256", Buffer.from(config.identityKey, "hex"))
    .update("codereview-ado-sync-key")
    .digest("hex")
    .slice(0, 16);
  const epicMarkers = new Set(
    [...items.keys()].map((id) => identity(config, id)),
  );
  for (const [id, number] of Object.entries(config.existingIssues)) {
    requireCondition(
      items.has(Number(id)) && issues.has(number),
      "An existing mapping points outside the current Epic or to a missing GitHub issue.",
    );
    classified.add(number);
    const marker = identity(config, Number(id));
    known.set(marker, number);
    mappedByIssue.set(number, marker);
  }
  requireCondition(
    config.githubOnlyIssues.every((number) => issues.has(number)),
    "A GitHub-only entry points to a missing issue.",
  );
  for (const issue of issues.values()) {
    const body = issue.body ?? "";
    const markers = [...body.matchAll(markerPattern)];
    const ids = [...body.matchAll(workItemPattern)].map(([, id]) => Number(id));
    if (ids.length) publicIds.set(issue.number, ids);
    requireCondition(
      markers.length <= 1,
      "A GitHub issue has multiple Azure DevOps sync identifiers.",
    );
    if (!markers.length) continue;
    const [, markerKey, marker] = markers[0];
    const inEpic = epicMarkers.has(marker);
    requireCondition(
      markerKey === keyId,
      "The sync markers use a different key. Restore the original sync identity key.",
    );
    requireCondition(
      (!inEpic || !githubOnly.has(issue.number)) &&
        (!mappedByIssue.has(issue.number) ||
          mappedByIssue.get(issue.number) === marker) &&
        (!known.has(marker) || known.get(marker) === issue.number),
      "A GitHub issue has a conflicting Azure DevOps sync identifier.",
    );
    if (inEpic) classified.add(issue.number);
    known.set(marker, issue.number);
    signedIssues.add(issue.number);
  }

  const unresolvedNumbers = new Set(
    [...issues.values()]
      .filter(
        (issue) =>
          milestoneNumber &&
          issue.milestone?.number === milestoneNumber &&
          !classified.has(issue.number),
      )
      .map(({ number }) => number),
  );
  const pending = [];
  const linked = [];
  const updates = [];
  const removed = [];
  const targets = new Map();
  const claimsById = new Map();
  for (const [number, ids] of publicIds) {
    if (githubOnly.has(number) || signedIssues.has(number)) continue;
    for (const id of ids) {
      const claims = claimsById.get(id) ?? new Set();
      claims.add(number);
      claimsById.set(id, claims);
    }
  }
  let skipped = 0;
  for (const [id, fields] of items) {
    if (fields["System.State"].trim().toLowerCase() === "removed") {
      removed.push(id);
      skipped++;
      continue;
    }
    const marker = identity(config, id);
    const visibleId = `Azure DevOps Work Item: ${id}`;
    const signedMarker = `<!-- codereview-ado-sync:${keyId}:${marker} -->`;
    if (known.has(marker)) {
      const number = known.get(marker);
      targets.set(id, issues.get(number));
      const ids = publicIds.get(number) ?? [];
      requireCondition(
        ids.length <= 1 && ids.every((publicId) => publicId === id),
        `GitHub #${number} has a conflicting Azure DevOps work item ID.`,
      );
      const additions = [];
      if (!ids.length) additions.push(visibleId);
      if (!signedIssues.has(number)) additions.push(signedMarker);
      if (!additions.length) {
        linked.push({ id, number });
        continue;
      }

      const originalBody = issues.get(number).body ?? "";
      const separator = originalBody ? "\n\n" : "";
      updates.push({
        id,
        number,
        originalBody,
        body: originalBody + separator + additions.join("\n\n"),
      });
      continue;
    }
    const isEpic = id === config.adoEpicId;
    if (
      isEpic
        ? !config.includeEpic
        : !eligibleTypes.has(fields["System.WorkItemType"])
    ) {
      if (!isEpic) skipped++;
      continue;
    }
    const title = fields["System.Title"]?.trim();
    requireCondition(
      title && title.length <= 256 && terminalText(title) === title,
      `Work item ${id} has an invalid GitHub issue title.`,
    );
    // A public claim needs confirmation through the private mapping or a signed marker.
    const claims = claimsById.get(id);
    if (claims) {
      for (const number of claims) unresolvedNumbers.add(number);
      continue;
    }
    const issue = {
      title,
      labels: githubLabels,
      body: `This issue tracks work for ${config.name} ${config.version}.\n\n${visibleId}\n\n${signedMarker}`,
    };
    const type = githubIssueTypes.get(fields["System.WorkItemType"]);
    if (type) issue.type = type;
    pending.push({ id, issue });
    targets.set(id, null);
  }

  const hierarchy = await planHierarchy({
    fetcher,
    base,
    headers,
    targets,
    parents,
    epicId: config.adoEpicId,
  });
  const placement = [];
  const placementConflicts = [];
  for (const [id, issue] of targets) {
    if (issue?.milestone && issue.milestone.number !== milestoneNumber) {
      placementConflicts.push(
        `GitHub #${issue.number} already belongs to milestone #${issue.milestone.number}; expected ${milestoneTitle}.`,
      );
      continue;
    }
    if (issue && projectUrl)
      requireCondition(
        positiveId(issue.id),
        `GitHub #${issue.number} is missing its Project item ID.`,
      );
    const assignMilestone = Boolean(issue && !issue.milestone);
    const addLabels = issue
      ? githubLabels.filter(
          (label) => !issue.labels?.some(({ name }) => name === label),
        )
      : [];
    const addToProject = Boolean(
      projectUrl && (!issue || !projectMembers.has(issue.id)),
    );
    if (assignMilestone || addLabels.length || addToProject) {
      placement.push({
        id,
        number: issue?.number ?? null,
        assignMilestone,
        addLabels,
        addToProject,
      });
    }
  }
  const unresolved = [...unresolvedNumbers]
    .sort((a, b) => a - b)
    .map((number) => issues.get(number));
  report(
    `${mode.toUpperCase()} | ${milestoneTitle} (${milestoneNumber ? "#" + milestoneNumber : "new milestone"})\n`,
  );
  report(
    `Source: ADO Epic #${config.adoEpicId} | ${terminalText(items.get(config.adoEpicId)["System.Title"])}`,
  );
  report(
    `Destination: ${githubRepository} | Project: ${projectTitle ?? "None"} | Labels: ${githubLabels.join(", ") || "None"}`,
  );
  if (!milestoneNumber) report(`CREATE MILESTONE ${milestoneTitle}`);
  for (const { id, number } of linked)
    report(
      `REUSE ADO ${id} → GitHub #${number} | ${terminalText(issues.get(number).title)}`,
    );
  for (const id of removed) report(`SKIP ADO ${id} | State: Removed`);
  for (const { id, number } of updates)
    report(
      `LINK ADO ${id} → GitHub #${number} | ${terminalText(issues.get(number).title)}`,
    );
  for (const { id, issue } of pending) {
    report(
      `CREATE ADO ${id} → ${terminalText(issue.title)} | Type: ${issue.type ?? "No type"} | Milestone: ${milestoneTitle} | Label: ${githubLabels.join(", ") || "None"}`,
    );
  }
  for (const change of placement) {
    const target = change.number
      ? `GitHub #${change.number}`
      : `new issue for ADO ${change.id}`;
    if (change.assignMilestone)
      report(`ASSIGN MILESTONE ${target} → ${milestoneTitle}`);
    if (change.addLabels.length)
      report(`ADD LABEL ${target} → ${change.addLabels.join(", ")}`);
    if (change.addToProject)
      report(`ADD TO PROJECT ${target} → ${projectTitle}`);
  }
  for (const conflict of placementConflicts)
    report(`MILESTONE CONFLICT ${conflict}`);
  for (const edge of hierarchy.changes)
    report(`ADD SUB-ISSUE ${edge.description}`);
  for (const edge of hierarchy.linked) report(`KEEP SUB-ISSUE ${edge}`);
  for (const conflict of hierarchy.conflicts)
    report(`HIERARCHY CONFLICT ${conflict}`);
  for (const issue of unresolved) {
    const ids = publicIds.get(issue.number);
    const declared = ids?.length ? ` | Declared ADO ID: ${ids.join(", ")}` : "";
    report(
      `RECONCILE GitHub #${issue.number} (${issue.state === "closed" ? "closed" : "open"}) | ${terminalText(issue.title)}${declared}`,
    );
  }
  report(
    `\nReused: ${linked.length} | To link: ${updates.length} | To create: ${pending.length} | Skipped: ${skipped} | Unreconciled: ${unresolved.length}`,
  );
  report(
    `Sub-issue links to add: ${hierarchy.changes.length} | Existing: ${hierarchy.linked.length} | Conflicts: ${hierarchy.conflicts.length}`,
  );
  if (unresolved.length)
    report("Apply is blocked until all unresolved issues are reconciled.");
  if (hierarchy.conflicts.length)
    report("Apply is blocked until all hierarchy conflicts are resolved.");
  if (placementConflicts.length)
    report("Apply is blocked until all milestone conflicts are resolved.");
  // The confirmation covers all planned GitHub writes, including issue placement.
  const planId = createHash("sha256")
    .update(
      JSON.stringify({
        source: [
          config.organization.toLowerCase(),
          config.project.toLowerCase(),
          config.adoEpicId,
          config.version,
        ],
        destination: {
          repository: githubRepository,
          project: githubProject,
          labels: githubLabels,
        },
        creates: pending.slice().sort((a, b) => a.id - b.id),
        updates: updates.slice().sort((a, b) => a.number - b.number),
        subIssues: hierarchy.changes
          .slice()
          .sort((a, b) => a.childId - b.childId),
        milestone: { number: milestoneNumber ?? null, title: milestoneTitle },
        placement: placement.slice().sort((a, b) => a.id - b.id),
      }),
    )
    .digest("hex");
  if (!apply) {
    if (previewFile) {
      const details = [];
      const proposedBodies = new Map(
        updates.map(({ number, body }) => [number, body]),
      );
      const targetDetails = (id) => {
        const parentId = parents.get(id);
        const parent = targets.get(parentId);
        let parentLabel = "Milestone root";
        if (parent) parentLabel = `GitHub #${parent.number} (ADO ${parentId})`;
        else if (targets.has(parentId))
          parentLabel = `New issue for ADO ${parentId}`;
        else if (parentId !== undefined && parentId !== config.adoEpicId)
          parentLabel = `ADO ${parentId} (unresolved)`;
        return {
          milestone: milestoneTitle,
          label: githubLabels.join(", "),
          project: projectTitle,
          repository: githubRepository,
          parentLabel,
        };
      };
      for (const [id, current] of targets) {
        if (!current) continue;
        const proposed = {
          body: proposedBodies.get(current.number) ?? current.body ?? "",
          ...targetDetails(id),
        };
        details.push({
          id,
          current,
          proposed,
          comments: await listComments(fetcher, base, headers, current),
        });
      }
      for (const { id, issue } of pending) {
        details.push({
          id,
          proposed: { ...issue, ...targetDetails(id) },
          comments: [],
        });
      }
      try {
        writePreviewReport(
          privateReportPath(previewFile),
          milestoneTitle,
          lines,
          details,
        );
      } catch {
        throw new SyncError(
          "Could not write the HTML preview. Choose an .html file under .private or in an existing folder outside the repository.",
        );
      }
    }
    return {
      planId,
      toCreate: pending.length,
      toLink: updates.length,
      toAttach: hierarchy.changes.length,
      hierarchyConflicts: hierarchy.conflicts.length,
      createMilestone: !milestoneNumber,
      toPlace: placement.length,
      milestoneConflicts: placementConflicts.length,
      unresolved: unresolved.map(({ number }) => number),
    };
  }
  requireCondition(
    unresolved.length === 0,
    "Reconcile the remaining GitHub issues before running apply.",
  );
  requireCondition(
    hierarchy.conflicts.length === 0,
    "Resolve the GitHub hierarchy conflicts before running apply.",
  );
  requireCondition(
    placementConflicts.length === 0,
    "Resolve the GitHub milestone conflicts before running apply.",
  );
  requireCondition(
    expectedPlan === undefined || planId === expectedPlan,
    "The plan changed since preview. Run preview again and review the new plan.",
  );
  if (
    !milestoneNumber ||
    pending.length ||
    placement.some(({ assignMilestone }) => assignMilestone)
  ) {
    const repository = await request(fetcher, "GitHub", base, headers);
    requireCondition(
      repository?.permissions?.push !== false,
      "The GitHub account needs push access to create or assign the milestone.",
    );
  }
  if (!milestoneNumber) {
    const created = await request(
      fetcher,
      "GitHub",
      `${base}/milestones`,
      headers,
      { title: milestoneTitle },
    );
    requireCondition(
      positiveId(created?.number) &&
        created.title === milestoneTitle &&
        created.state === "open",
      "GitHub did not confirm the new milestone.",
    );
    milestoneNumber = created.number;
    report(`CREATED MILESTONE ${milestoneTitle} (#${milestoneNumber})`);
  }
  for (const { id, number, originalBody, body } of updates) {
    const url = `${base}/issues/${number}`;
    const current = await request(fetcher, "GitHub", url, headers);
    requireCondition(
      current?.number === number &&
        !current.pull_request &&
        (current.body ?? "") === originalBody,
      `GitHub #${number} changed since planning. Run preview again before updating it.`,
    );
    const updated = await request(
      fetcher,
      "GitHub",
      url,
      headers,
      { body },
      { method: "PATCH" },
    );
    requireCondition(
      updated?.number === number && updated.body === body,
      `GitHub #${number} did not return the expected description after the update.`,
    );
    report(`LINKED ADO ${id} → GitHub #${number}`);
  }
  for (const { id, issue } of pending) {
    const created = await request(
      fetcher,
      "GitHub",
      `${base}/issues`,
      headers,
      { ...issue, milestone: milestoneNumber },
    );
    requireCondition(
      positiveId(created?.number),
      "GitHub did not return the created issue number.",
    );
    report(`CREATED ADO ${id} → GitHub #${created.number}`);
    requireCondition(
      created.milestone?.number === milestoneNumber,
      `GitHub created #${created.number} without the requested milestone. Assign the milestone before continuing.`,
    );
    requireCondition(
      githubLabels.every((label) =>
        created.labels?.some(({ name }) => name === label),
      ),
      `GitHub created #${created.number} without the requested label. Check repository permissions before continuing.`,
    );
    requireCondition(
      !issue.type || created.type?.name === issue.type,
      `GitHub created #${created.number} without the requested ${issue.type} type. Check repository permissions before continuing.`,
    );
    targets.set(id, created);
  }
  for (const { id, assignMilestone, addLabels, addToProject } of placement) {
    const issue = targets.get(id);
    const url = `${base}/issues/${issue.number}`;
    if (assignMilestone) {
      const current = await request(fetcher, "GitHub", url, headers);
      requireCondition(
        current?.number === issue.number &&
          !current.pull_request &&
          (!current.milestone || current.milestone.number === milestoneNumber),
        `The milestone on GitHub #${issue.number} changed. Run preview again.`,
      );
      if (!current.milestone) {
        const updated = await request(
          fetcher,
          "GitHub",
          url,
          headers,
          { milestone: milestoneNumber },
          { method: "PATCH" },
        );
        requireCondition(
          updated?.number === issue.number &&
            updated.milestone?.number === milestoneNumber,
          `GitHub did not assign the milestone to #${issue.number}.`,
        );
        report(`ASSIGNED MILESTONE #${issue.number} → ${milestoneTitle}`);
      }
    }
    if (addLabels.length) {
      const labels = await request(
        fetcher,
        "GitHub",
        `${url}/labels`,
        headers,
        { labels: addLabels },
      );
      requireCondition(
        Array.isArray(labels) &&
          addLabels.every((label) => labels.some(({ name }) => name === label)),
        `GitHub did not add the label to #${issue.number}.`,
      );
      report(`ADDED LABEL #${issue.number} → ${addLabels.join(", ")}`);
    }
    if (addToProject) {
      requireCondition(
        positiveId(issue.id),
        `GitHub #${issue.number} is missing its Project item ID.`,
      );
      const added = await request(
        fetcher,
        "GitHub Projects",
        `${projectUrl}/items`,
        projectHeaders,
        { type: "Issue", id: issue.id },
        { allowNotModified: true },
      );
      requireCondition(
        added === null || added?.content?.id === issue.id,
        `GitHub did not confirm adding #${issue.number} to the Project.`,
      );
      report(`ADDED TO PROJECT #${issue.number} → ${projectTitle}`);
    }
  }
  for (const { parentId, childId } of hierarchy.changes) {
    const parent = targets.get(parentId);
    const child = targets.get(childId);
    requireCondition(
      positiveId(parent?.id) && positiveId(child?.id),
      "GitHub did not return the IDs needed to add the sub-issue.",
    );
    const current = await readGitHubParent(
      fetcher,
      base,
      headers,
      child.number,
    );
    if (current?.id === parent.id) continue;
    requireCondition(
      current === null,
      `GitHub #${child.number} gained a different parent. Run preview again.`,
    );
    const attached = await request(
      fetcher,
      "GitHub",
      `${base}/issues/${parent.number}/sub_issues`,
      headers,
      {
        sub_issue_id: child.id,
        replace_parent: false,
      },
    );
    requireCondition(
      attached?.id === child.id,
      `GitHub did not confirm the link for issue #${child.number}.`,
    );
    report(`ADDED SUB-ISSUE #${parent.number} → #${child.number}`);
  }
}

async function runCli() {
  const usage =
    "Usage: sync-ado-issues.mjs preview <private-config.json> [--version <X.Y.Z>] [--json [--report <private-report.html>]] | apply <private-config.json> <plan-id> [--version <X.Y.Z>]";
  let args;
  try {
    args = parseArgs({
      allowPositionals: true,
      options: {
        json: { type: "boolean" },
        report: { type: "string" },
        version: { type: "string" },
      },
    });
  } catch {
    throw new SyncError(usage);
  }
  const [mode, configPath, expectedPlan, ...extra] = args.positionals;
  const { json: jsonOutput, report: previewFile, version } = args.values;
  requireCondition(
    configPath &&
      !extra.length &&
      ((mode === "preview" && !expectedPlan && (!previewFile || jsonOutput)) ||
        (mode === "apply" &&
          !jsonOutput &&
          !previewFile &&
          /^[a-f0-9]{64}$/.test(expectedPlan ?? ""))),
    usage,
  );
  let configJson;
  try {
    configJson = readFileSync(configPath, "utf8").replace(/^\uFEFF/, "");
  } catch {
    throw new SyncError("Could not read the private config file.");
  }

  const lines = [];
  const options = {
    mode,
    configJson,
    version,
    adoToken: process.env.ADO_WORK_ITEMS_PAT,
    githubToken: process.env.GH_TOKEN,
    expectedPlan,
    previewFile,
    report: jsonOutput
      ? (line) => lines.push(line)
      : (line) => console.log(line),
  };
  if (mode === "preview") {
    const plan = await sync(options);
    console.log(
      jsonOutput
        ? JSON.stringify({ ...plan, lines })
        : `Plan ID: ${plan.planId}`,
    );
    return;
  }

  const lockPath = join(tmpdir(), "cmf-codereview-ado-sync.lock");
  let releaseLock;
  try {
    releaseLock = acquireApplyLock(lockPath);
  } catch (error) {
    throw new SyncError(
      `Could not acquire the local apply lock: ${error.message}`,
    );
  }
  try {
    await sync(options);
  } finally {
    releaseLock();
  }
}

if (
  process.argv[1] &&
  import.meta.url === pathToFileURL(process.argv[1]).href
) {
  try {
    await runCli();
  } catch (error) {
    console.error(
      error instanceof SyncError
        ? error.message
        : "Unexpected issue sync failure.",
    );
    process.exitCode = 1;
  }
}
