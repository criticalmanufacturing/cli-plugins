#!/usr/bin/env node

"use strict";

const { spawn, spawnSync } = require("child_process");
const fs = require("fs");
const path = require("path");
const { AI_REVIEW_VERSION, BEDROCK_SDK_VERSION, aiVenvPath } = require("./utils");

function pythonCommand() {
  const candidates = process.platform === "win32"
    ? [["py", ["-3"]], ["python", []]]
    : [["python3", []], ["python", []]];
  for (const [command, args] of candidates) {
    const result = spawnSync(command, [...args, "-c",
      "import ensurepip, sys, venv; sys.exit(sys.version_info < (3, 10))"], { stdio: "ignore" });
    if (result.status === 0) return { command, args };
  }
  return null;
}

async function runStage(label, command, args) {
  const start = Date.now();
  console.log(`${label}...`);
  const progress = setInterval(() => {
    console.log(`${label}... ${Math.round((Date.now() - start) / 1000)}s elapsed`);
  }, 10000);
  try {
    await new Promise((resolve, reject) => {
      // Package-manager output may contain registry credentials.
      const child = spawn(command, args, { stdio: "ignore" });
      child.once("error", () => reject(new Error(`${label} could not start.`)));
      child.once("close", code => {
        if (code === 0) resolve();
        else reject(new Error(`${label} failed (exit code ${code ?? "unknown"}).`));
      });
    });
  } finally {
    clearInterval(progress);
  }
}

async function installAiReview() {
  const venv = aiVenvPath();
  const pip = process.platform === "win32"
    ? path.join(venv, "Scripts", "python.exe")
    : path.join(venv, "bin", "python");
  if (!fs.existsSync(pip) || spawnSync(pip, ["-m", "pip", "--version"], { stdio: "ignore" }).status !== 0) {
    const python = pythonCommand();
    if (!python) {
      throw new Error("Python 3.10+ with venv and ensurepip is required. On Debian/Ubuntu, install python3-venv in the devcontainer image.");
    }

    await runStage("Creating the Python environment", python.command, [...python.args, "-m", "venv", venv]);
  }

  await runStage(`Installing AI reviewer ${AI_REVIEW_VERSION}`, pip,
    ["-m", "pip", "install", "--no-input", "--disable-pip-version-check",
      `code-review-ai-cli[bedrock]==${AI_REVIEW_VERSION}`, `boto3==${BEDROCK_SDK_VERSION}`]);
}

installAiReview().catch(error => {
  console.log(error.message);
  process.exitCode = 1;
});
