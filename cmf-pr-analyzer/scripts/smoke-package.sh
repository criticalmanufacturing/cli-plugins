#!/usr/bin/env bash
set -Eeuo pipefail

analyzer_archive="$(realpath "$1")"
scanner_archive="$(realpath "$2")"
script_dir="$(cd "$(dirname "$0")" && pwd)"
repository_root="$(cd "$script_dir/../.." && pwd)"

tar -xOf "$analyzer_archive" package/LICENSE | cmp "$repository_root/LICENSE" -
analyzer_metadata="$(tar -xOf "$analyzer_archive" package/package.json)"
analyzer_version="$(node -e '
  const metadata = JSON.parse(process.argv[1]);
  if (metadata.name !== "@criticalmanufacturing/pr-analyzer" || metadata.license !== "MIT") {
    throw new Error("Analyzer archive must declare the MIT license");
  }
  console.log(metadata.version);
' "$analyzer_metadata")"

install_dir="$(mktemp -d)"
trap 'rm -rf -- "$install_dir"' EXIT
npm install --global --prefix "$install_dir/npm" \
  --registry=https://registry.npmjs.org/ --no-audit --no-fund \
  --allow-scripts=@criticalmanufacturing/pr-analyzer,@criticalmanufacturing/codereview \
  "$scanner_archive" "$analyzer_archive"

analyzer="$install_dir/npm/bin/cmf-pr-analyzer"
test "$("$analyzer" --version)" = "$analyzer_version"

cd "$install_dir"
git init -q fixture
cd fixture
git -c user.email=ci@example.test -c user.name=CI commit --allow-empty -qm baseline

business_dir=Cmf.Demo.Business
source_dir="$business_dir/Cmf.Demo.Orchestration"
mkdir -p "$source_dir"
printf '%s\n' '{"packageType":"Business"}' > "$business_dir/cmfpackage.json"
cat > "$source_dir/Example.cs" <<'CS'
class Example
{
    void Run(System.Collections.Generic.IEnumerable<dynamic> items)
    {
        foreach (var item in items)
        {
            item.Load();
        }
    }
}
CS

"$analyzer" analyze --run-roslyn
test -s .cmf-pr-analyzer/results.html
test -s .cmf-pr-analyzer/results.md
test -s .cmf-pr-analyzer/results.roslyn.json
node -e '
  const sarif = JSON.parse(require("node:fs").readFileSync(".cmf-pr-analyzer/results.sarif", "utf8"));
  if (!sarif.runs.some(run => run.results.some(result => result.ruleId === "LoadInsideLoop"))) {
    throw new Error("The packaged analyzer did not report LoadInsideLoop");
  }
'
