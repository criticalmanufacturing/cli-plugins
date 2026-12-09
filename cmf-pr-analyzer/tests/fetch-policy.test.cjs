"use strict";

const assert = require("node:assert/strict");
const { execFile } = require("node:child_process");
const { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } = require("node:fs");
const http = require("node:http");
const { once } = require("node:events");
const { tmpdir } = require("node:os");
const path = require("node:path");
const { test } = require("node:test");
const { promisify } = require("node:util");

const exec = promisify(execFile);
const policyName = "@criticalmanufacturing/pr-review-policy";
const fetcher = path.resolve(__dirname, "../npm/fetch-policy.js");

test("the configured feed supplies its latest policy independently of scoped npm configuration", async t => {
  const temp = realpathSync(tmpdir());
  const stage = mkdtempSync(path.join(temp, "cmf-policy-test-"));
  t.after(() => {
    if (path.dirname(realpathSync(stage)) === temp) {
      rmSync(stage, { recursive: true, force: true });
    }
  });

  const config = path.join(stage, "user.npmrc");
  writeFileSync(config, "@criticalmanufacturing:registry=http://127.0.0.1:1/\n");
  const env = { ...process.env, NPM_CONFIG_USERCONFIG: config };
  const packages = new Map();
  for (const version of ["1.2.0", "1.2.1"]) {
    const source = path.join(stage, version);
    mkdirSync(source);
    const metadata = { name: policyName, version, scripts: { postinstall: "node -e \"process.exit(1)\"" } };
    writeFileSync(path.join(source, "package.json"), JSON.stringify(metadata));
    writeFileSync(path.join(source, "review-policy.json"), "\uFEFF{\"model\":\"opus\"}");
    writeFileSync(path.join(source, "review_prompt.md"), `Review policy ${version}`);
    const args = ["pack", "--pack-destination", stage, "--ignore-scripts", "--json"];
    if (process.platform === "win32") {
      args.unshift(path.join(path.dirname(process.execPath), "node_modules", "npm", "bin", "npm-cli.js"));
    }
    const { stdout } = await exec(process.platform === "win32" ? process.execPath : "npm", args, { cwd: source, env });
    const [{ filename }] = JSON.parse(stdout);
    packages.set(version, { metadata, archive: readFileSync(path.join(stage, filename)) });
  }

  let latest = "1.2.0";
  const server = http.createServer((request, response) => {
    const route = decodeURIComponent(request.url);
    if (route === `/${policyName}`) {
      const versions = Object.fromEntries([...packages].map(([version, { metadata }]) =>
        [version, { ...metadata, dist: { tarball: `${env.CMF_REVIEW_NPM_REGISTRY}${version}.tgz` } }]));
      response.setHeader("Content-Type", "application/json");
      response.end(JSON.stringify({ name: policyName, "dist-tags": { latest }, versions }));
    } else {
      const entry = packages.get(route.slice(1, -4));
      response.statusCode = entry ? 200 : 404;
      response.end(entry?.archive);
    }
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  t.after(() => server.close());
  env.CMF_REVIEW_NPM_REGISTRY = `http://127.0.0.1:${server.address().port}/`;
  for (const version of packages.keys()) {
    latest = version;
    const { stdout } = await exec(process.execPath, [fetcher], { cwd: stage, env, timeout: 30000 });
    const policy = JSON.parse(stdout);
    assert.equal(policy.packageVersion, version);
    assert.equal(policy.settings.model, "opus");
    assert.equal(Buffer.from(policy.prompt, "base64").toString("utf8"), `Review policy ${version}`);
  }
});
