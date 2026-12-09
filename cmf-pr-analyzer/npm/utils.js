"use strict";

const path = require("path");
const os = require("os");
const { chmodSync } = require("node:fs");

function bundledRuntime() {
  const platform = { win32: "win", linux: "linux", darwin: "osx" }[process.platform];
  return platform && process.arch === "x64" ? `${platform}-x64` : null;
}

function analyzerBinary(runtime) {
  const name = process.platform === "win32" ? "cmf-pr-analyzer.exe" : "cmf-pr-analyzer";
  return path.join(__dirname, "dist", runtime, name);
}

function scannerBinary(runtime) {
  const packageRoot = path.dirname(require.resolve("@criticalmanufacturing/codereview/package.json"));
  const name = process.platform === "win32" ? "cmf-codereview.exe" : "cmf-codereview";
  return path.join(packageRoot, "dist", runtime, name);
}

function prepareExecutable() {
  // npm archives packed on Windows can lose Unix execute bits.
  const runtime = bundledRuntime();
  if (runtime && process.platform !== "win32") {
    chmodSync(analyzerBinary(runtime), 0o755);
    chmodSync(scannerBinary(runtime), 0o755);
  }
}

const AI_REVIEW_VERSION = "2.5.0";
const BEDROCK_SDK_VERSION = "1.44.20";
function aiVenvPath() {
  const cacheDirectory = process.platform === "win32"
    ? process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local")
    : process.env.XDG_CACHE_HOME || path.join(os.homedir(), ".cache");
  return path.resolve(cacheDirectory, "cmf-pr-analyzer", `ai-review-${AI_REVIEW_VERSION}-bedrock-${BEDROCK_SDK_VERSION}`);
}

module.exports = { bundledRuntime, analyzerBinary, scannerBinary, prepareExecutable, AI_REVIEW_VERSION, BEDROCK_SDK_VERSION, aiVenvPath };
