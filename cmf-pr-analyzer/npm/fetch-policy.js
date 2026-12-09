"use strict";

const { spawnSync } = require("node:child_process");
const { mkdtempSync, readFileSync, realpathSync, rmSync } = require("node:fs");
const { tmpdir } = require("node:os");
const path = require("node:path");

const packageName = "@criticalmanufacturing/pr-review-policy";
const registry = process.env.CMF_REVIEW_NPM_REGISTRY || "https://dev.criticalmanufacturing.io/repository/npm-public/";
const temp = realpathSync(tmpdir());
const stage = mkdtempSync(path.join(temp, "cmf-pr-policy-download-"));

try {
  const args = [
    "install", `${packageName}@latest`, "--prefix", stage, "--global=false", "--registry", registry,
    `--@criticalmanufacturing:registry=${registry}`,
    "--cache", path.join(stage, "cache"), "--no-package-lock", "--no-audit", "--no-fund",
    "--ignore-scripts", "--offline=false", "--fetch-retries", "0", "--fetch-timeout", "20000",
    "--loglevel=error"
  ];
  // npm.cmd is a shell script. Run its Node entry point directly on Windows.
  const onWindows = process.platform === "win32";
  if (onWindows) {
    args.unshift(path.join(path.dirname(process.execPath), "node_modules", "npm", "bin", "npm-cli.js"));
  }
  const result = spawnSync(onWindows ? process.execPath : "npm", args, { cwd: stage, encoding: "utf8" });
  if (result.error || result.status !== 0) {
    const code = /^npm (?:ERR!|error) code ([A-Z0-9]+)$/m.exec(result.stderr || "")?.[1];
    console.error(code || "DOWNLOAD_FAILED");
    process.exitCode = 1;
  } else {
    const policyPath = path.join(stage, "node_modules", packageName);
    const metadata = JSON.parse(readFileSync(path.join(policyPath, "package.json"), "utf8"));
    const settings = JSON.parse(readFileSync(path.join(policyPath, "review-policy.json"), "utf8").replace(/^\uFEFF/, ""));
    const prompt = readFileSync(path.join(policyPath, "review_prompt.md")).toString("base64");
    process.stdout.write(JSON.stringify({ packageVersion: metadata.version, settings, prompt }));
  }
} catch (error) {
  // Do not surface package contents, npm credentials or feed URLs in review logs.
  console.error(error instanceof SyntaxError || error.code === "ENOENT" ? "MALFORMED_PACKAGE" : "DOWNLOAD_FAILED");
  process.exitCode = 1;
} finally {
  if (path.dirname(realpathSync(stage)) === temp) {
    rmSync(stage, { recursive: true, force: true });
  }
}
