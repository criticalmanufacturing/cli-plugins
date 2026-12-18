from contextlib import redirect_stderr
from hashlib import sha256
import importlib.util
from io import StringIO
import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Barrier, Event
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from src.config import ReviewConfig

script = Path(__file__).resolve().parents[1] / "npm" / "azure-repos-review.py"
spec = importlib.util.spec_from_file_location("azure_repos_review", script)
adapter = importlib.util.module_from_spec(spec)
sys.path.insert(0, str(script.parent))
try:
    spec.loader.exec_module(adapter)
    local_spec = importlib.util.spec_from_file_location("local_review", script.with_name("local-review.py"))
    local_adapter = importlib.util.module_from_spec(local_spec)
    local_spec.loader.exec_module(local_adapter)
finally:
    sys.path.remove(str(script.parent))
from review_scope import ReviewScope, is_binary_path, preview
from review_dependencies import changed_unpinned_dependencies
from review_notes import with_domain_notes
from review_roslyn import MAX_HINTS, MAX_HINT_BYTES, with_roslyn_notes
from review_secrets import MASK, SecretRedactor

base = "a" * 40
source = "b" * 40
pr = "git/repositories/repo/pullrequests/68"
changes = pr + "/iterations/3/changes"
diff = """diff --git a/One.cs b/One.cs
--- a/One.cs
+++ b/One.cs
@@ -2,3 +2,3 @@
 context before
-removed
+added
 context after
<adaptive_diff file="One.cs">
+++ b/not-a-file.cs
</adaptive_diff>
diff --git a/Two.cs b/Two.cs
--- /dev/null
+++ b/Two.cs
@@ -0,0 +1,2 @@
+level
+
"""


class AzureReposReviewTests(unittest.TestCase):
    def test_only_changed_floating_mcp_launch_arguments_are_reported(self):
        source = """{
  "servers": {
    "changed": {"command":"npx","args":["-y","--registry","https://example.test/","@scope/tool@latest-cm"]},
    "pinned": {"command":"npx","args":["@scope/other@2.7.0-onprem"]},
    "local": {"command":"npx","args":["--no-install","@scope/local"]},
    "existing": {"command":"npx","args":["@scope/existing@next"]},
    "data": {"command":"node","args":["not-installed@latest"]}
  }
}"""
        added = {n: line for n, line in enumerate(source.splitlines(), 1) if n in (3, 4, 5, 7)}
        result = changed_unpinned_dependencies({".vscode/mcp.json": added, "package.json": added},
                                               lambda _: source)
        self.assertEqual(result, [{"file": ".vscode/mcp.json", "line": 3, "package": "@scope/tool@latest-cm"}])

    def test_domain_notes_follow_each_bundle_and_preserve_existing_context(self):
        notes = json.dumps({"deployment": "Version agreement.", "orchestration": "Bulk identity.",
                            "dee": "Validate through the caller."})
        with patch.dict(os.environ, {"CMF_PR_AI_DOMAIN_NOTES": notes}):
            review = with_domain_notes(lambda _, diff, files, context, full_code_scan: context)
        context = "Shared Roslyn anchors."
        self.assertEqual(review(None, "", [{"file": "Data/DEEs/Check.cs"}], context),
                         context + "\n\nCMF domain contracts:\n- Validate through the caller.")
        files = [{"file": "Business\\Project.Orchestration\\Action.cs"},
                 {"file": "Builds/PR-Changes.yml"}, {"file": "cmfpackage.json"}]
        self.assertEqual(review(None, "", files, context),
                         context + "\n\nCMF domain contracts:\n- Bulk identity.\n- Version agreement.")
        self.assertEqual(review(None, "", [{"file": "Tests/Checks.runsettings"}], context), context)

    def test_roslyn_notes_match_the_changed_line_and_only_expose_structured_evidence(self):
        def hint(path, line, code, rule="OrchestrationSingularInsideLoop"):
            return {"path": path, "line": line, "column": None, "rule": rule, "severity": "High",
                    "method": "Track", "lineHash": sha256(code.encode()).hexdigest(),
                    "snippet": "Unredacted source stays private.", "description": "Never forward free-form text."}

        with TemporaryDirectory() as directory:
            data = Path(directory) / "roslyn.json"
            exact = hint("One.cs", 3, "added")
            data.write_text(json.dumps([
                exact, exact, hint("One.cs", 4, "context after"),
                hint("One.cs", 3, "previous revision", "AnotherRule"),
                hint("Two.cs", 1, "level", "LoadInsideLoop"),
                hint("Removed.cs", 2, "removed"),
            ]), encoding="utf-8")
            with patch.dict(os.environ, {"CMF_PR_AI_ROSLYN_CONTEXT": str(data)}):
                review = with_roslyn_notes(lambda _, diff, files, context, full_code_scan: (context, []))
        first, second = diff.split("diff --git a/Two.cs", 1)
        with redirect_stderr(StringIO()):
            context, _ = review(None, first, [], "Existing instructions.")
            other_context, _ = review(None, "diff --git a/Two.cs" + second, [], "")
        self.assertTrue(context.startswith("Existing instructions."))
        self.assertIn("Report separate failures even on the same line.", context)
        self.assertEqual(json.loads(context.rsplit("\n", 1)[1]), [
            {"path": "One.cs", "line": 3, "rule": "OrchestrationSingularInsideLoop", "severity": "High", "method": "Track"}
        ])
        self.assertIn("LoadInsideLoop", other_context)
        self.assertNotIn("OrchestrationSingularInsideLoop", other_context)
        self.assertEqual(review(None, first.replace("+added", "+[CMF-REDACTED]"), [], "No hints."), ("No hints.", []))
        self.assertEqual(review(None, "", [], "Other bundle."), ("Other bundle.", []))

    def test_roslyn_references_are_only_accepted_for_evidence_in_the_same_bundle(self):
        finding_id = "a" * 64
        kind = "query-execution-in-loop"
        marker = f"cmf-roslyn:{finding_id}:{kind}"
        with TemporaryDirectory() as directory:
            data = Path(directory) / "roslyn.json"
            data.write_text(json.dumps([{
                "path": "One.cs", "line": 3, "column": None, "rule": "QueryExecuteInsideLoop",
                "lineHash": sha256(b"added").hexdigest(), "findingLine": 10, "findingId": finding_id, "kind": kind
            }]), encoding="utf-8")
            def model(_, diff, files, context, full_code_scan):
                return context, [
                    {"file": "One.cs", "line": 3, "reference": marker},
                    {"file": "One.cs", "line": 4, "reference": marker},
                    {"file": "Two.cs", "line": 1, "reference": marker},
                    {"file": "One.cs", "line": 3, "reference": marker.replace(kind, "load-in-loop")},
                    {"file": "One.cs", "line": 3, "reference": "https://example.test/docs"}
                ]
            with patch.dict(os.environ, {"CMF_PR_AI_ROSLYN_CONTEXT": str(data)}):
                review = with_roslyn_notes(model)
        with redirect_stderr(StringIO()):
            context, comments = review(None, diff, [])
        self.assertEqual(json.loads(context.rsplit("\n", 1)[1])[0]["findingLine"], 10)
        self.assertEqual(comments[0]["roslynId"], finding_id)
        self.assertEqual(comments[0]["roslynKind"], kind)
        for comment in comments[1:4]:
            self.assertNotIn("reference", comment)
            self.assertNotIn("roslynId", comment)
        self.assertEqual(comments[4]["reference"], "https://example.test/docs")
        _, comments = review(None, diff.replace("+added", "+[CMF-REDACTED]"), [])
        self.assertTrue(all("roslynId" not in comment for comment in comments))

    def test_roslyn_notes_are_bounded_per_bundle(self):
        with TemporaryDirectory() as directory:
            data = Path(directory) / "roslyn.json"
            long_path = "src/" + "a" * 280 + ".cs"
            data.write_text(json.dumps([
                {"path": long_path, "line": line, "column": None, "rule": "SomeRule",
                 "lineHash": sha256(b"added").hexdigest()} for line in range(1, 21)
            ]), encoding="utf-8")
            with patch.dict(os.environ, {"CMF_PR_AI_ROSLYN_CONTEXT": str(data)}):
                review = with_roslyn_notes(lambda _, diff, files, context, full_code_scan: (context, []))
        patch_text = f"--- /dev/null\n+++ b/{long_path}\n@@ -0,0 +1,20 @@\n" + "+added\n" * 20
        with redirect_stderr(StringIO()):
            context, _ = review(None, patch_text, [], "")
            content = context.rsplit("\n", 1)[1]
        self.assertLessEqual(len(content.encode()), MAX_HINT_BYTES)
        self.assertLessEqual(len(json.loads(content)), MAX_HINTS)
        self.assertGreater(len(json.loads(content)), 0)

    def test_redacts_old_and_new_xml_passwords_and_keeps_added_line_positions(self):
        redactor = SecretRedactor()
        patch_text = """diff --git a/test.runsettings b/test.runsettings
--- a/test.runsettings
+++ b/test.runsettings
@@ -7,3 +7,3 @@
 <Parameters>
-<Parameter name="Password" value="old-example-value" />
+<Parameter value="new-example-value" name="Password" />
 </Parameters>
<adaptive_diff file="test.runsettings">
anotherReference = "new-example-value"
</adaptive_diff>
"""
        redacted = redactor.redact_diff(patch_text)
        self.assertNotIn("old-example-value", redacted)
        self.assertNotIn("new-example-value", redacted)
        self.assertEqual(adapter.added_lines(redacted), {
            "test.runsettings": {8: f'<Parameter value="{MASK}" name="Password" />'}
        })
        self.assertEqual(redactor.report({"comments": []})["redactions"],
                         [{"file": "test.runsettings", "line": 8}])

    def test_masks_multiline_keys_and_preserves_nonliteral_configuration(self):
        redactor = SecretRedactor()
        patch_text = """diff --git a/config b/config
--- /dev/null
+++ b/config
@@ -0,0 +1,5 @@
+password: ${DEMO_PASSWORD}
+-----BEGIN OPENSSH PRIVATE KEY-----
+test-private-material
+-----END OPENSSH PRIVATE KEY-----
+enableFeature: true
<adaptive_diff file="config">
-----BEGIN PRIVATE KEY-----
additional-private-material
-----END PRIVATE KEY-----
</adaptive_diff>
"""
        redacted = redactor.redact_diff(patch_text)
        self.assertNotIn("test-private-material", redacted)
        self.assertNotIn("additional-private-material", redacted)
        self.assertEqual(adapter.added_lines(redacted)["config"], {
            1: "password: ${DEMO_PASSWORD}", 2: MASK, 3: MASK, 4: MASK, 5: "enableFeature: true",
        })
        self.assertEqual(redactor.report({"comments": []})["redactions"], [{"file": "config", "line": 2}])

    def test_masks_requests_before_sdk_and_http_and_removes_echoes_from_report(self):
        redactor = SecretRedactor()
        client = SimpleNamespace(meta=SimpleNamespace(service_model=SimpleNamespace(service_name="bedrock-runtime")))
        captured = []
        payload = {"modelId": "pinned-model", "messages": [{"content": [{"text": 'clientSecret = "demo-credential"'}]}]}
        sdk = redactor.guard_sdk(lambda client, operation, params: captured.append(params))
        sdk(client, "Converse", payload)
        http = redactor.guard_http(lambda url, **kwargs: captured.append(json.loads(kwargs["data"])))
        http("https://bedrock-runtime.eu-central-1.amazonaws.com/model/test/converse",
             data=json.dumps(payload))
        self.assertEqual(len(captured), 2)
        for request in captured:
            self.assertEqual(request["modelId"], "pinned-model")
            self.assertIn(MASK, json.dumps(request))
            self.assertNotIn("demo-credential", json.dumps(request))
        self.assertNotIn("demo-credential", json.dumps(redactor.report({"summary": "Echo: demo-credential"})))

    def test_masks_connection_credentials_and_xml_attributes_with_angle_brackets(self):
        diff = """diff --git a/config b/config
--- /dev/null
+++ b/config
@@ -0,0 +1,3 @@
+server: "Server=local;Password=sample-db-secret;Database=demo"
+url: https://operator:sample-url-secret@example.test/
+<Parameter name="Password" value="sample>xml-secret" />
"""
        redactor = SecretRedactor()
        redacted = redactor.redact_diff(diff)
        self.assertEqual(adapter.added_lines(redacted)["config"], {
            1: f'server: "Server=local;Password={MASK};Database=demo"',
            2: f"url: https://operator:{MASK}@example.test/",
            3: f'<Parameter name="Password" value="{MASK}" />',
        })
        self.assertEqual(redactor.report({"comments": []})["redactions"],
                         [{"file": "config", "line": line} for line in (1, 2, 3)])

    def test_splits_an_oversized_hunk_at_real_post_image_lines(self):
        batches = sys.modules["review_batches"]
        large = "diff --git a/One.cs b/One.cs\n--- a/One.cs\n+++ b/One.cs\n@@ -0,0 +31,4 @@\n"
        large += "\n".join("+" + "a" * 60 + str(i) for i in range(4))
        omitted = []
        planned = list(batches.bounded_bundles([{"diff": large, "files_summary": []}],
            adapter.added_lines, lambda _: [], lambda: omitted.append(True), budget=310))
        additions = {}
        for bundle in planned:
            self.assertLessEqual(len(batches.encoded(bundle["diff"])), 310)
            additions.update(adapter.added_lines(bundle["diff"])["One.cs"])
        self.assertGreater(len(planned), 1)
        self.assertEqual(additions, adapter.added_lines(large)["One.cs"])
        self.assertEqual(omitted, [])

    def test_enforces_request_limit_before_calling_bedrock(self):
        batches = sys.modules["review_batches"]
        checkpoint = batches.BundleCheckpoint(None, [], lambda _: True)
        with self.assertRaises(batches.RequestTooLarge):
            checkpoint.review({"text": "é" * batches.MAX_REQUEST_BYTES}, lambda: self.fail("Sent oversized request"))
        self.assertEqual(checkpoint.requested, 0)

    def test_planner_caps_file_count_and_tokens_before_bedrock(self):
        batches = sys.modules["review_batches"]
        source_diff = "\n".join(
            f"diff --git a/{i}.cs b/{i}.cs\n--- a/{i}.cs\n+++ b/{i}.cs\n@@ -0,0 +1 @@\n+{i}"
            for i in range(17))
        original = batches.make_bundle([source_diff], lambda _: [])
        omitted = Mock()
        plan = list(batches.bounded_bundles([original], adapter.added_lines, lambda _: [], omitted))
        self.assertEqual([len(adapter.added_lines(item["diff"])) for item in plan], [6, 6, 5])
        tighter = list(batches.bounded_bundles([original], adapter.added_lines, lambda _: [], omitted, token_budget=110))
        self.assertGreater(len(tighter), len(plan))
        self.assertEqual(adapter.added_lines("\n".join(item["diff"] for item in tighter)), adapter.added_lines(source_diff))
        omitted.assert_not_called()
        send = Mock()
        with patch.object(batches, "MAX_INPUT_TOKENS", 50):
            with self.assertRaises(batches.RequestTooLarge):
                batches.limit_bedrock_call(send)(None, "central policy " * 20, "diff")
        send.assert_not_called()

    def test_subdivides_only_the_bundle_that_exceeds_the_provider_limit(self):
        batches = sys.modules["review_batches"]
        paths = Mock()

        class FakeClient:
            def __init__(self, _):
                self.last_token_estimate = None

            def review_pr(self, diff, files_summary, context, full_code_scan):
                files = tuple(adapter.added_lines(diff))
                paths(files)
                if len(files) > 1:
                    raise batches.RequestTooLarge()
                return "Reviewed", [{"file": files[0]}]

        separate = diff.split("diff --git a/Two.cs")[0].replace("One.cs", "Three.cs")
        summarize = lambda _: []
        prototype = SimpleNamespace(config=SimpleNamespace(), last_token_estimate=None)
        fail = Mock()
        with redirect_stderr(StringIO()):
            _, comments = batches.review_bundles(None, prototype,
                [batches.make_bundle([diff], summarize), batches.make_bundle([separate], summarize)], "",
                on_failure=fail, summarize=summarize, client_factory=FakeClient)
        self.assertEqual([comment["file"] for comment in comments], ["One.cs", "Two.cs", "Three.cs"])
        self.assertCountEqual([call.args[0] for call in paths.call_args_list], [
            ("One.cs", "Two.cs"), ("One.cs",), ("Two.cs",), ("Three.cs",)])
        fail.assert_not_called()

    def test_retries_only_missing_bundles_and_invalidates_changed_input(self):
        batches = sys.modules["review_batches"]
        response = {"output": {"message": {"content": [{"text": '{"summary":"ok","comments":[]}'}]}},
                    "stopReason": "end_turn"}
        with TemporaryDirectory() as cache:
            first = batches.BundleCheckpoint(cache, [1, "source"], adapter.structured_bedrock_response)
            first.review({"diff": "first"}, lambda: response, "eu-central-1")
            with self.assertRaises(adapter.LLMError):
                first.review({"diff": "second"}, self.fail_provider, "eu-central-1")
            continued = batches.BundleCheckpoint(cache, [1, "source"], adapter.structured_bedrock_response)
            continued.review({"diff": "first"}, lambda: self.fail("Repeated successful request"), "eu-central-1")
            continued.review({"diff": "second"}, lambda: response, "eu-central-1")
            self.assertEqual((continued.reused, continued.requested), (1, 1))
            changed = batches.BundleCheckpoint(cache, [2, "new source"], adapter.structured_bedrock_response)
            changed.review({"diff": "first"}, lambda: response, "eu-central-1")
            self.assertEqual((changed.reused, changed.requested), (0, 1))
            self.assertEqual(len(list(Path(cache).glob("*.json"))), 3)

    @staticmethod
    def fail_provider():
        raise adapter.LLMError("Provider execution failed")

    def test_cache_ignores_only_the_temporary_prompt_path(self):
        batches = sys.modules["review_batches"]
        first_path = "/tmp/cmf-pr-policy-first/review_prompt.md"
        second_path = "/tmp/cmf-pr-policy-next/review_prompt.md"
        response = {"output": {"message": {"content": [{"text": '{"summary":"ok","comments":[]}'}]}},
                    "stopReason": "end_turn"}

        def request(prompt_file, file_diff=diff, system="shared policy"):
            message = f"[Custom context loaded from {prompt_file}]\n\n<diff>\n{file_diff}</diff>"
            return {"system": [{"text": system}], "messages": [{"content": [
                {"text": adapter.normalize_review_prompt(message, str.strip, prompt_file)}]}]}

        with TemporaryDirectory() as cache:
            scope = [68, source]
            cold = batches.BundleCheckpoint(cache, scope, adapter.structured_bedrock_response)
            cold.review(request(first_path), lambda: response)
            continued = batches.BundleCheckpoint(cache, scope, adapter.structured_bedrock_response)
            continued.review(request(second_path), lambda: self.fail("Temporary path invalidated cache"))
            changed_diff = diff.replace("+added", f"+[Custom context loaded from {second_path}]")
            changed = request(second_path, changed_diff)
            self.assertIn(f"+[Custom context loaded from {second_path}]",
                          changed["messages"][0]["content"][0]["text"])
            continued.review(changed, lambda: response)
            continued.review(request(second_path, system="different policy"), lambda: response)
            self.assertEqual((continued.reused, continued.requested), (1, 2))

    def test_retries_recoverable_provider_errors_once(self):
        recovered = {"stopReason": "end_turn", "output": {"message": {
            "content": [{"text": '{"summary":"ok","comments":[]}'}]}}}
        timeout = adapter.ClientError({"Error": {"Code": "ModelTimeoutException"}}, "Converse")
        blocked = adapter.ClientError({"Error": {"Code": "AccessDeniedException"}}, "Converse")
        retry = Mock()
        transient = Mock(side_effect=[timeout, recovered])
        permanent = Mock(side_effect=blocked)
        with patch.object(adapter, "sleep"):
            self.assertEqual(adapter.retry_bedrock(transient, adapter.retryable_bedrock_response, retry), recovered)
            with self.assertRaises(adapter.ClientError):
                adapter.retry_bedrock(permanent, adapter.retryable_bedrock_response, retry)
        self.assertEqual((transient.call_count, permanent.call_count, retry.call_count), (2, 1, 1))

    def test_reads_post_image_positions_without_including_context_blocks(self):
        actual = adapter.added_lines(diff)
        self.assertEqual(actual, {"One.cs": {3: "added"}, "Two.cs": {1: "level", 2: ""}})
        self.assertIsNone(adapter.added_lines(diff.replace("+level\n", "")))

    def test_bad_section_does_not_discard_coverage_for_other_files(self):
        self.assertEqual(adapter.complete_file_additions(diff.replace("+level\n", "")),
                         {"One.cs": {3: "added"}})

    def test_binary_scope_matches_extensions_without_excluding_text_names(self):
        self.assertTrue(is_binary_path("/images/setup.PNG"))
        self.assertTrue(is_binary_path("/Lib/Example.dll"))
        self.assertTrue(is_binary_path("/Libs/Package.TGZ"))
        self.assertFalse(is_binary_path("/images/setup.PNG.md"))
        self.assertFalse(is_binary_path("/Libs/Package.tgz.md"))
        self.assertFalse(is_binary_path("/Builds/Dockerfile"))

    def test_scope_accepts_optional_directory_names_file_names_and_relative_paths(self):
        scope = ReviewScope(["Libs/", "ExportedObjects/", "MasterDatas/", "package-lock.json",
                             "front/package.json", "docs/generated/"])
        for excluded in ("Libs/impl.cs", "/Features/Core/ExportedObjects/data.xml",
                         "backend\\MasterDatas\\sample.csv", "UI/PACKAGE-LOCK.JSON",
                         "front/package.json", "docs/generated/manual.md"):
            self.assertFalse(scope.includes(excluded), excluded)
        for included in ("LibsExtra/impl.cs", "backend/MasterData/seed.json", "ExportedObjects.cs",
                         "package.json", "backend/front/package.json", "app/docs/generated/manual.md",
                         "packages.lock.json", "fixtures/plan.xlsm"):
            self.assertTrue(scope.includes(included), included)
        self.assertTrue(ReviewScope().includes("Libs/impl.cs"))

    def test_preview_uses_the_same_rules_and_preserves_central_exclusions(self):
        project = [".agents/skills/", "IoT/Driver/AutomationWorkFlows/", "snapshot.json"]
        central = ["Libs/", "package-lock.json"]
        files = ["image.png", "Libs/test.cs", "UI/package-lock.json", ".Agents/skills/X.md",
                 "IoT/Driver/AutomationWorkFlows/Export.json", "Data/snapshot.json",
                 "IoT/Driver/src/driver.ts", ".github/workflows/test.yml", "Tests/Example.cs"]
        rows = list(preview(files, ReviewScope(central), ReviewScope(project)))
        self.assertEqual([row["decision"] for row in rows],
                         ["binary", "central", "central", "project", "project", "project",
                          "candidate", "candidate", "candidate"])
        scope = ReviewScope(central + project)
        self.assertEqual([row["path"] for row in rows if row["decision"] == "candidate"],
                         [path for path in files if scope.includes(path)])

    def test_local_scope_filters_renames_and_imported_context_before_reading(self):
        git = local_adapter.git_utils.GitUtils
        files = [{"path": "/Public.cs", "original_path": "/Internal/Old.cs"},
                 {"path": "/Internal/New.cs"}, {"path": "/Kept.cs"}]

        def invoke():
            client = git(validate=False)
            self.assertEqual(client.get_local_changed_files(), [files[-1]])
            self.assertEqual(client._get_local_file_content("/Internal/Hidden.cs", "WORKTREE"), "")
            self.assertEqual(client._get_local_file_content("/Kept.cs", "WORKTREE"), "allowed")
            return 0

        with (patch.dict(os.environ, {"CMF_PR_AI_EXCLUDE_PATHS": '["Internal/"]'}),
              patch.object(git, "get_local_changed_files", return_value=files),
              patch.object(git, "_get_local_file_content", return_value="allowed") as read,
              patch.object(local_adapter.ai_review, "main", side_effect=invoke)):
            self.assertEqual(local_adapter.main(), 0)
            read.assert_called_once()

    def test_reads_pinned_local_blob_without_using_worktree_or_losing_next_file(self):
        with TemporaryDirectory() as repo:
            def git(*args):
                return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()

            git("init", "--quiet")
            file = Path(repo) / "With spaces.cs"
            file.write_bytes("class Original { /* ação */ }\n".encode())
            git("add", "--", file.name)
            tree = git("write-tree")
            file.write_text("changed worktree", encoding="utf-8")
            with adapter.GitBlobs(repo) as blobs:
                self.assertIsNone(blobs.read("0" * 40, file.name))
                self.assertIsNone(blobs.read(tree, "bad\npath"))
                self.assertEqual(blobs.read(tree, "/" + file.name), "class Original { /* ação */ }\n")

    def test_builds_large_diff_from_the_pinned_trees(self):
        with TemporaryDirectory() as repo:
            def git(*args):
                return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()

            git("init", "--quiet")
            file = Path(repo) / "With spaces.cs"
            original = ["class Example {", "    int Before;", "}"]
            updated = ["class Example {", "    int After;", "}"]
            file.write_text("\n".join(original) + "\n", encoding="utf-8")
            git("add", "--", file.name)
            before = git("write-tree")
            file.write_text("\n".join(updated) + "\n", encoding="utf-8")
            git("add", "--", file.name)
            after = git("write-tree")
            file.write_text("changed worktree", encoding="utf-8")
            path = "/" + file.name
            with adapter.GitBlobs(repo) as blobs, patch.object(adapter, "NATIVE_DIFF_MIN_LINES", 3):
                diff = adapter.build_pinned_diff(blobs, before, after, path, path, original, updated)
                self.assertEqual(adapter.added_lines("\n".join(diff)), {file.name: {2: updated[1]}})
                self.assertIsNone(adapter.build_pinned_diff(blobs, before, after, path, "/Old.cs", original, updated))
                self.assertIsNone(adapter.build_pinned_diff(blobs, "bad-ref", after, path, path, original, updated))

    def test_runs_multiple_bundles_concurrently_and_preserves_output_order(self):
        started = Barrier(3, timeout=3)

        class FakeClient:
            def __init__(self, _):
                self.last_token_estimate = None

            def review_pr(self, diff, files_summary, context, full_code_scan):
                started.wait()
                return diff, [{"file": diff}]

        prototype = SimpleNamespace(config=SimpleNamespace(), last_token_estimate=None)
        bundles = [{"diff": name, "files_summary": []} for name in ("first", "second", "third")]
        progress = StringIO()
        with redirect_stderr(progress):
            summary, comments = adapter.review_bundles(None, prototype, bundles, "", client_factory=FakeClient)
        self.assertIn("**Bundle 1/3:** first\n\n**Bundle 2/3:** second", summary)
        self.assertEqual([item["file"] for item in comments], ["first", "second", "third"])
        self.assertIn("Processing 3 review bundles.", progress.getvalue())
        self.assertIn("Processed 3/3 review bundles.", progress.getvalue())

    def test_retains_other_findings_when_one_bundle_fails(self):
        class FakeClient:
            def __init__(self, _):
                self.last_token_estimate = None

            def review_pr(self, diff, files_summary, context, full_code_scan):
                if diff == "failed":
                    raise adapter.LLMError("Provider execution failed")
                return diff, [{"file": diff}]

        prototype = SimpleNamespace(config=SimpleNamespace(), last_token_estimate=None)
        bundles = [{"diff": name, "files_summary": []} for name in ("first", "failed", "third")]
        failures = []
        with redirect_stderr(StringIO()):
            summary, comments = adapter.review_bundles(
                None, prototype, bundles, "", on_failure=lambda: failures.append(True), client_factory=FakeClient)
        self.assertIn("**Bundle 3/3:** third", summary)
        self.assertEqual([item["file"] for item in comments], ["first", "third"])
        self.assertEqual(failures, [True])

    def test_progress_does_not_wait_for_an_earlier_slow_bundle(self):
        progress = Event()

        class Output(StringIO):
            def write(self, text):
                if "Processed 5/6 review bundles." in text:
                    progress.set()
                return super().write(text)

        class FakeClient:
            def __init__(self, _):
                self.last_token_estimate = None

            def review_pr(self, diff, files_summary, context, full_code_scan):
                if diff == "first" and not progress.wait(timeout=5):
                    raise TimeoutError("Progress waited for the first bundle")
                return diff, [{"file": diff}]

        prototype = SimpleNamespace(config=SimpleNamespace(), last_token_estimate=None)
        names = ["first", "second", "third", "fourth", "fifth", "sixth"]
        bundles = [{"diff": name, "files_summary": []} for name in names]
        with redirect_stderr(Output()):
            _, comments = adapter.review_bundles(None, prototype, bundles, "", client_factory=FakeClient)
        self.assertEqual([item["file"] for item in comments], names)

    def test_prompt_normalization_preserves_blank_hunk_context_and_literal_diff_tags(self):
        patch_text = diff.replace(" context before", " ").replace("+added", "+<diff>")
        prompt = f"Context\n\n\n<diff>\n{patch_text}\n</diff>\n\n\nClosing context."
        original_normalize = adapter.llm_client._normalize_prompt_spacing
        previous = adapter.review_diff(original_normalize(prompt))
        expected = {"One.cs": {3: "<diff>"}, "Two.cs": {1: "level", 2: ""}}
        self.assertNotEqual(expected, adapter.added_lines(previous.group("patch")))

        normalized = adapter.normalize_review_prompt(prompt, original_normalize)
        block = adapter.review_diff(normalized)
        self.assertEqual(patch_text, block.group("patch"))
        self.assertEqual(expected, adapter.added_lines(block.group("patch")))
        self.assertTrue(normalized.startswith("Context\n\n<diff>\n"))
        self.assertTrue(normalized.endswith("</diff>\n\nClosing context."))

    def test_pages_iteration_changes_and_stops_at_zero_continuation(self):
        requests = []

        def page(path, params, api_version):
            requests.append((path, params, api_version))
            if params["$skip"] == 0:
                return {"changeEntries": [1], "nextSkip": 100, "nextTop": 75}
            return {"changeEntries": [2], "nextSkip": 0, "nextTop": 0}

        self.assertEqual(adapter.read_change_pages(page, changes, "7.1"), [1, 2])
        self.assertEqual(requests, [
            (changes, {"$skip": 0, "$top": 100, "$compareTo": 0}, "7.1"),
            (changes, {"$skip": 100, "$top": 75, "$compareTo": 0}, "7.1"),
        ])

    def test_fails_when_a_continuation_repeats_a_page(self):
        def page(path, params, api_version):
            return {"changeEntries": [1], "nextSkip": 100, "nextTop": 100}

        with self.assertRaisesRegex(adapter.TFSError, "invalid iteration changes continuation"):
            adapter.read_change_pages(page, changes)

    def test_tracks_exact_reviewed_files_for_both_bedrock_transports(self):
        one_file = diff.split("diff --git a/Two.cs")[0]
        two_first = "diff --git a/Two.cs b/Two.cs\n--- a/Two.cs\n+++ b/Two.cs\n@@ -0,0 +1 @@\n+level"
        two_second = "diff --git a/Two.cs b/Two.cs\n--- a/Two.cs\n+++ b/Two.cs\n@@ -0,0 +2 @@\n+"
        for transport, prompt_diff, reason, comments, expected_submitted, expected_reviewed, truncated in (
            ("http", diff, "end_turn", [], 2, 2, False),
            ("http", diff, "end_turn", ["unstructured"], 2, 0, False),
            ("sdk", diff, "end_turn", [], 2, 2, False),
            ("sdk", diff, "end_turn", [], 2, 2, True),
            ("sdk", diff, "max_tokens", [], 2, 0, False),
            ("sdk", diff, "end_turn", ["unstructured"], 2, 0, False),
            ("sdk", one_file, "end_turn", [], 1, 1, False),
            ("sdk", diff.replace("+level\n", ""), "end_turn", [], 1, 1, False),
            ("sdk", diff.replace("+added", "+different"), "end_turn", [], 1, 1, False),
            ("sdk", (one_file, two_first), "end_turn", [], 1, 1, False),
            ("sdk", (one_file, two_first, two_second), "end_turn", [], 2, 2, False),
            ("sdk-missing", diff, "end_turn", [], 2, 2, False),
        ):
            with self.subTest(transport=transport, reason=reason, reviewed=expected_reviewed):
                missing = transport == "sdk-missing"
                file_reads = []

                def api(client, path, params=None, api_version=None):
                    if path == pr:
                        return {"sourceRefName": "refs/heads/topic", "targetRefName": "refs/heads/main"}
                    if path == pr + "/iterations":
                        return {"value": [
                            {"id": 3, "sourceRefCommit": {"commitId": source}, "commonRefCommit": {"commitId": base}},
                            {"id": 4, "sourceRefCommit": {"commitId": "c" * 40}, "commonRefCommit": {"commitId": base}},
                        ]}
                    if path == changes:
                        entries = [
                            {"item": {"path": "/One.cs"}}, {"item": {"path": "/Two.cs"}},
                            {"item": {"path": "/App/MasterData/Control.json"}, "changeType": "add"},
                            {"item": {"path": "/Public.cs"}, "originalPath": "/MasterData/Old.cs",
                             "changeType": "rename"},
                            {"item": {"path": "/Removed.cs"}, "changeType": "delete"},
                        ]
                        if missing:
                            entries.append({"item": {"path": "/Missing.cs"}, "changeType": "edit"})
                        return {"changeEntries": entries}
                    self.fail(f"Unexpected GET: {path}")

                def file_content(client, repository, file_path, version="", version_type="branch"):
                    file_reads.append((file_path, version, version_type))
                    return ""

                def build_diff(client, repository, pr_id, **kwargs):
                    client._get(pr)
                    self.assertEqual([x["id"] for x in client._get(pr + "/iterations")["value"]], [3])
                    selected = client._get(changes)["changeEntries"]
                    self.assertNotIn("/Public.cs", [entry["item"]["path"] for entry in selected])
                    with self.assertRaises(adapter.TFSError):
                        client._get_file_content(repository, "/MasterData/Old.cs", "topic")
                    client._get_file_content(repository, "/One.cs", "topic")
                    client._get_file_content(repository, "/One.cs", "main")
                    return diff.replace(" context before", " ")

                content = json.dumps({"summary": "Reviewed", "comments": comments})
                response = {"stopReason": reason, "output": {"message": {"content": [{"text": content}]}}}

                def invoke_review():
                    client = adapter.tfs_client.TFSClient(ReviewConfig())
                    self.assertEqual(client.session.headers["Authorization"], "Bearer test-token")
                    self.assertEqual(client._api_url("git/repositories"),
                                     "https://ado.example.com/tfs/Collection/Project%20Name/_apis/git/repositories?api-version=7.0")
                    self.assertTrue(client.config.dry_run)
                    self.assertFalse(client.config.auto_post_comments)
                    client.get_pull_request_diff("repo", 68)
                    self.assertEqual(file_reads, [("/One.cs", source, "commit"), ("/One.cs", base, "commit")])
                    if truncated:
                        _, was_truncated = adapter.ai_review.GitUtils(validate=False).truncate_diff_per_file(diff, 1)
                        self.assertTrue(was_truncated)
                    for part in (prompt_diff,) if isinstance(prompt_diff, str) else prompt_diff:
                        patch_text = part.replace(" context before", " ")
                        message = adapter.llm_client._normalize_prompt_spacing(f"<diff>\n{patch_text}\n</diff>")
                        prompt = {"messages": [{"content": [{"text": message}]}]}
                        def request_review():
                            if transport == "http":
                                return adapter.requests.post(
                                    "https://bedrock-runtime.eu-central-1.amazonaws.com/model/test/converse",
                                    data=json.dumps(prompt))
                            client = SimpleNamespace(meta=SimpleNamespace(service_model=SimpleNamespace(service_name="bedrock-runtime")))
                            return adapter.BaseClient._make_api_call(client, "Converse", prompt)

                        if reason != "end_turn" or comments:
                            with self.assertRaisesRegex(adapter.LLMError, "complete, structured review"):
                                request_review()
                        else:
                            request_review()

                    formatter = adapter.ReviewFormatter(output_format="json")
                    result = json.loads(formatter.format_structured_comments([], "Reviewed"))
                    complete = expected_reviewed == 2 and not truncated and not missing
                    self.assertEqual(result["schemaVersion"], 1)
                    self.assertEqual(result["tool"], "ai-code-review")
                    self.assertEqual(result["status"], "complete" if complete else "partial")
                    self.assertEqual(result["warnings"], ["truncated-diff"] if truncated else [])
                    self.assertEqual(result["complete"], complete)
                    reviewed = ["Two.cs"] if isinstance(prompt_diff, str) and "+different" in prompt_diff else ["One.cs", "Two.cs"][:expected_reviewed]
                    self.assertEqual(result["coverage"], {
                        "iteration": 3, "changedFiles": 6 if missing else 5, "reviewableFiles": 2,
                        "submittedFiles": expected_submitted, "reviewedFiles": expected_reviewed,
                        "excludedFiles": 2, "filesWithoutAdditions": 1,
                        "reviewedPaths": reviewed})
                    return 0

                with (patch.dict(os.environ, {
                    "CMF_PR_AI_COLLECTION": "https://ado.example.com/tfs/Collection/",
                    "CMF_PR_AI_PROJECT": "Project Name",
                    "CMF_PR_AI_REPOSITORY": "repo",
                    "CMF_PR_AI_TOKEN": "test-token",
                    "CMF_PR_AI_TOKEN_SCHEME": "Bearer",
                    "CMF_PR_AI_PR": "68",
                    "CMF_PR_AI_ITERATION": "3",
                    "CMF_PR_AI_BASE": base,
                    "CMF_PR_AI_SOURCE": source,
                    "CMF_PR_AI_EXCLUDE_PATHS": '["MasterData/"]',
                }), patch.object(adapter.TFSClient, "_get", api),
                      patch.object(adapter.TFSClient, "_get_file_content", file_content),
                      patch.object(adapter.TFSClient, "get_pull_request_diff", build_diff),
                      patch.object(adapter.ai_review, "main", side_effect=invoke_review),
                      patch.object(adapter, "sleep"),
                      patch.object(adapter.requests, "post", return_value=SimpleNamespace(ok=True, json=lambda: response)) as http,
                      patch.object(adapter.BaseClient, "_make_api_call", return_value=response) as sdk):
                    self.assertEqual(adapter.main(), 0)
                    provider = http if transport == "http" else sdk
                    bundle_count = 1 if isinstance(prompt_diff, str) else len(prompt_diff)
                    attempts = 2 if comments else 1
                    self.assertEqual(provider.call_count, bundle_count * attempts)


if __name__ == "__main__":
    unittest.main()
