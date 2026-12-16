import { lstatSync, realpathSync, writeFileSync } from "node:fs";
import {
  basename,
  dirname,
  extname,
  isAbsolute,
  join,
  relative,
  resolve,
  sep,
} from "node:path";
import { fileURLToPath } from "node:url";

const repo = realpathSync(fileURLToPath(new URL("../..", import.meta.url)));
const ignored = join(repo, "scripts", "ado-issue-sync", ".private");
const entities = {
  "&": "&amp;",
  "<": "&lt;",
  ">": "&gt;",
  '"': "&quot;",
  "'": "&#39;",
};
const escape = (value) =>
  String(value ?? "").replace(/[&<>"']/g, (char) => entities[char]);

function isWithin(parent, path) {
  const subpath = relative(parent, path);
  return (
    subpath !== ".." && !subpath.startsWith(".." + sep) && !isAbsolute(subpath)
  );
}

export function privateReportPath(input) {
  const path = resolve(input);
  if (extname(path).toLowerCase() !== ".html")
    throw new Error("The preview file must have an .html extension.");
  const directory = realpathSync(dirname(path));
  const destination = join(directory, basename(path));
  if (lstatSync(destination, { throwIfNoEntry: false })?.isSymbolicLink()) {
    throw new Error("Choose a preview file that is not a symbolic link.");
  }
  if (isWithin(repo, destination) && !isWithin(ignored, destination)) {
    throw new Error(
      "Save the preview under .private or outside the repository.",
    );
  }
  return destination;
}

function renderIssue({ id, current, proposed, comments }) {
  const issue = current ?? proposed;
  const title = current
    ? "GitHub #" + current.number + " · " + issue.title
    : "New issue · " + issue.title;
  const unchanged = current && (current.body ?? "") === proposed.body;
  const status = !current
    ? "Create"
    : unchanged
      ? "Keep description"
      : "Update description";
  const fields = {
    "Planned action": status,
    "ADO work item ID": id,
    State: current
      ? issue.state_reason
        ? issue.state + " (" + issue.state_reason + ")"
        : issue.state
      : "Open",
    "Issue type": current
      ? (current.type?.name ?? "No type")
      : (proposed.type ?? "No type"),
    "Parent in plan": proposed.parentLabel,
    "Current milestone": current?.milestone?.title,
    "Current labels": current?.labels?.map(({ name }) => name).join(", "),
    "Target milestone": proposed.milestone,
    "Required label": proposed.label,
    "Target Project": proposed.project,
    Assignees: issue.assignees?.map(({ login }) => login).join(", "),
    Author: issue.user?.login,
    Created: issue.created_at,
    Updated: issue.updated_at,
    Closed: issue.closed_at,
    Comments: comments.length,
  };
  const details = Object.entries(fields)
    .map(
      ([name, value]) =>
        "<div><dt>" +
        escape(name) +
        "</dt><dd>" +
        escape(value === 0 ? 0 : value || "—") +
        "</dd></div>",
    )
    .join("");
  const link =
    current &&
    '<p><a href="https://github.com/' +
      escape(proposed.repository) +
      "/issues/" +
      current.number +
      '">Open issue on GitHub</a></p>';
  const before =
    current &&
    "<details><summary>Current description (Markdown)</summary><pre>" +
      escape(current.body) +
      "</pre></details>";
  const discussion = comments.length
    ? "<details><summary>Existing comments (" +
      comments.length +
      ")</summary>" +
      comments
        .map(
          (comment) =>
            "<section><h3>" +
            escape(comment.user?.login || "Unknown author") +
            " · " +
            escape(comment.created_at) +
            "</h3><pre>" +
            escape(comment.body) +
            "</pre></section>",
        )
        .join("") +
      "</details>"
    : "";
  return (
    "<article><h2>" +
    escape(title) +
    "</h2>" +
    (link || "") +
    "<dl>" +
    details +
    "</dl>" +
    "<h3>Proposed description (Markdown)</h3><pre>" +
    escape(proposed.body) +
    "</pre>" +
    (before || "") +
    discussion +
    "</article>"
  );
}

export function writePreviewReport(path, title, lines, issues) {
  const html =
    '<!doctype html><html lang="en"><head><meta charset="utf-8">' +
    '<meta name="viewport" content="width=device-width, initial-scale=1">' +
    "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">" +
    "<title>" +
    escape(title) +
    " · Sync preview</title><style>" +
    "body{font:16px/1.5 system-ui,sans-serif;background:#f3f5f8;color:#18233a;margin:0;padding:24px}" +
    "main{max-width:1060px;margin:auto}article{margin:24px 0;padding:24px;background:white;border:1px solid #d5dce7;border-radius:12px}" +
    "h1,h2,h3{line-height:1.2}dl{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:12px}dt{font-weight:650}dd{margin:0}" +
    "pre{white-space:pre-wrap;overflow-wrap:anywhere;background:#edf1f7;padding:14px;border-radius:6px;line-height:1.45}" +
    "a{color:#154698}summary{cursor:pointer;font-weight:650}details{margin-top:16px}</style></head>" +
    "<body><main><h1>" +
    escape(title) +
    " · Sync preview</h1>" +
    "<p>Private simulation. This report does not publish changes.</p><h2>Planned changes</h2><pre>" +
    escape(lines.join("\n")) +
    "</pre>" +
    issues.map(renderIssue).join("") +
    "</main></body></html>";
  writeFileSync(path, html, "utf8");
}
