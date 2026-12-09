"use strict";

const { spawnSync } = require("node:child_process");
const {
  copyFileSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync,
  readlinkSync, realpathSync, rmSync, symlinkSync, writeFileSync
} = require("node:fs");
const { homedir, tmpdir } = require("node:os");
const path = require("node:path");
const { parseArgs } = require("node:util");
const { bundledRuntime } = require("./npm/utils");

const npmCli = process.env.npm_execpath;

function run(command, args, options = {}) {
  const result = spawnSync(command, args, { ...options, stdio: "inherit" });
  if (result.error) {
    throw result.error;
  }
  if (result.status !== 0) {
    throw new Error(`${path.basename(command)} exited with ${result.status ?? result.signal}.`);
  }
}

function packAnalyzer(stage, runtime) {
  const project = "cmf-pr-analyzer";
  console.log(`Building and packaging ${project} for ${runtime}...`);
  const source = path.join(__dirname, "..", project);
  const packageSource = path.join(source, "npm");
  const manifest = require(path.join(packageSource, "package.json"));
  const destination = path.join(stage, project);
  mkdirSync(destination);

  for (const file of ["package.json", ...manifest.files.filter(file => file !== "dist")]) {
    copyFileSync(path.join(packageSource, file), path.join(destination, file));
  }
  const packageReadme = path.join(packageSource, "README.md");
  copyFileSync(existsSync(packageReadme) ? packageReadme : path.join(source, "README.md"),
    path.join(destination, "README.md"));

  const args = [
    "publish", path.join(source, "src", `${project}.csproj`),
    "-c", "Release", "-r", runtime, "--self-contained",
    "--artifacts-path", path.join(stage, "artifacts"),
    "-o", path.join(destination, "dist", runtime),
    "/p:IncludeSourceRevisionInInformationalVersion=false",
    "/p:PublishSingleFile=true"
  ];
  run("dotnet", args);
  run(process.execPath, [npmCli, "pack", destination, "--pack-destination", stage, "--loglevel=error"], { cwd: stage });
  const archiveName = manifest.name.slice(1).replace("/", "-");
  return path.join(stage, `${archiveName}-${manifest.version}.tgz`);
}

function install() {
  if (!npmCli) {
    throw new Error("Run this installer with npm run install:local.");
  }
  const runtime = bundledRuntime();
  if (!runtime) {
    throw new Error(`No bundled runtime for ${process.platform}-${process.arch}.`);
  }

  const { values } = parseArgs({
    options: { prefix: { type: "string" }, "scanner-package": { type: "string" } }
  });
  const env = { ...process.env };
  // npm --prefix <project> run sets the child npm prefix to the source directory.
  for (const key of Object.keys(env)) {
    if (key.toLowerCase() === "npm_config_prefix" && path.resolve(env[key]) === __dirname) {
      delete env[key];
    }
  }
  const workingDirectory = process.env.INIT_CWD || process.cwd();
  const isWindows = process.platform === "win32";
  const dataDirectory = isWindows
    ? env.LOCALAPPDATA || path.join(homedir(), "AppData", "Local")
    : env.XDG_DATA_HOME || path.join(homedir(), ".local", "share");
  const installDirectory = values.prefix
    ? path.resolve(workingDirectory, values.prefix)
    : path.resolve(dataDirectory, "cmf-pr-analyzer");
  const npmPrefix = path.join(installDirectory, "npm");
  const scanner = values["scanner-package"] && path.resolve(workingDirectory, values["scanner-package"]);
  if (scanner && !existsSync(scanner)) {
    throw new Error(`The official cmf-codereview archive was not found: ${scanner}`);
  }
  const registry = env.CMF_REVIEW_NPM_REGISTRY;
  const scopedRegistry = registry ? [`--@criticalmanufacturing:registry=${registry}`] : [];

  const temporaryDirectory = realpathSync(tmpdir());
  const stage = mkdtempSync(path.join(temporaryDirectory, "cmf-pr-analyzer-install-"));
  try {
    const analyzer = packAnalyzer(stage, runtime);
    console.log(`Installing the packages into ${npmPrefix}...`);
    // On Windows the analyzer uses the scanner executable directly from its bundle.
    const installOptions = isWindows ? ["--ignore-scripts"] : [];
    run(process.execPath, [npmCli, "install", "--global", "--prefer-offline", "--no-audit", "--no-fund",
      ...installOptions, "--prefix", npmPrefix, ...scopedRegistry, ...(scanner ? [scanner] : []), analyzer], { cwd: stage, env });
    const commandDirectory = path.join(installDirectory, "commands");
    const command = isWindows ? "cmf-pr-analyzer.cmd" : "cmf-pr-analyzer";
    exposeAnalyzerCommand(commandDirectory, npmPrefix, command, isWindows);
    console.log(`Command directory: ${commandDirectory}`);
    console.log(`With that directory on PATH, run ${command} in the Git repository you want to review.`);
  } finally {
    if (path.dirname(realpathSync(stage)) === temporaryDirectory) {
      rmSync(stage, { recursive: true, force: true });
    }
  }
}

function exposeAnalyzerCommand(commandDirectory, npmPrefix, command, isWindows) {
  mkdirSync(commandDirectory, { recursive: true });
  const launcher = path.join(commandDirectory, command);
  const npmCommand = path.join(npmPrefix, ...(isWindows ? [] : ["bin"]), command);
  const relativeTarget = path.relative(commandDirectory, npmCommand);
  const script = `@echo off\r\n"%~dp0${relativeTarget}" %*\r\n`;
  const existing = lstatSync(launcher, { throwIfNoEntry: false });
  if (existing) {
    const ours = isWindows
      ? existing.isFile() && readFileSync(launcher, "utf8") === script
      : existing.isSymbolicLink() && readlinkSync(launcher) === relativeTarget;
    if (!ours) {
      throw new Error(`The command path is already in use: ${launcher}`);
    }
    return;
  }
  if (isWindows) {
    writeFileSync(launcher, script, { flag: "wx" });
  } else {
    symlinkSync(relativeTarget, launcher);
  }
}

try {
  install();
} catch (error) {
  console.error(`Unable to install CMF PR Analyzer: ${error.message}`);
  process.exitCode = 1;
}
