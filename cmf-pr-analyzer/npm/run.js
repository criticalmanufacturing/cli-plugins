#!/usr/bin/env node

"use strict";

const { spawn } = require("child_process");
const path = require("path");
const fs = require("fs");
const { bundledRuntime, analyzerBinary, scannerBinary, aiVenvPath } = require("./utils");

const runtime = bundledRuntime();
if (!runtime) {
  console.error(`No bundled cmf-pr-analyzer runtime for ${process.platform}-${process.arch}.`);
  process.exit(2);
}

const isWindows = process.platform === "win32";
const binaryPath = analyzerBinary(runtime);
if (!fs.existsSync(binaryPath)) {
  console.error(`Installed analyzer binary was not found: ${binaryPath}`);
  process.exit(2);
}

const venvBin = path.join(aiVenvPath(), isWindows ? "Scripts" : "bin");
let scanner;
try {
  scanner = scannerBinary(runtime);
} catch {
  console.error("The static scanner package is missing. Reinstall @criticalmanufacturing/pr-analyzer.");
  process.exit(2);
}
const useManagedAi = process.env.CMF_PR_ANALYZER_SKIP_AI_INSTALL !== "1";
const environment = {
  ...process.env,
  CMF_PR_ANALYZER_POLICY_FETCHER: path.join(__dirname, "fetch-policy.js"),
  CMF_PR_ANALYZER_ROSLYN_EXECUTABLE: scanner,
  CMF_PR_ANALYZER_ROSLYN_ENRICHED_OUTPUT: "1",
  CMF_PR_ANALYZER_AI_INSTALLER: useManagedAi ? path.join(__dirname, "install-ai.js") : "",
  CMF_PR_ANALYZER_AI_EXECUTABLE: useManagedAi ? path.join(venvBin, isWindows ? "ai-review.exe" : "ai-review") : "",
  CMF_PR_ANALYZER_AI_PYTHON: useManagedAi ? path.join(venvBin, isWindows ? "python.exe" : "python") : "",
  CMF_PR_ANALYZER_AI_AZURE_ADAPTER: useManagedAi ? path.join(__dirname, "azure-repos-review.py") : "",
  CMF_PR_ANALYZER_AI_LOCAL_ADAPTER: useManagedAi ? path.join(__dirname, "local-review.py") : "",
};

const child = spawn(binaryPath, process.argv.slice(2), {
  stdio: "inherit",
  env: environment
});

child.on("error", error => {
  console.error(`Unable to start cmf-pr-analyzer: ${error.message}`);
  process.exitCode = 2;
});
child.on("close", code => {
  process.exitCode = code ?? 2;
});
