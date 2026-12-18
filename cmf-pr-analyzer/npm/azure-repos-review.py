"""Azure Repos authentication and coverage for the managed code-review-ai-cli."""

import json
import os
import re
import sys
from threading import Lock
from time import monotonic, sleep
from unittest.mock import patch
from urllib.parse import quote, urlsplit

import requests
from botocore.client import BaseClient
from botocore.exceptions import ClientError, ConnectionClosedError, EndpointConnectionError, ReadTimeoutError
from src import ai_review, llm_client, tfs_client
from src.formatter import ReviewFormatter
from src.llm_client import LLMClient, LLMError
from src.tfs_client import TFSClient, TFSError

from git_blobs import GitBlobs
from review_batches import (BundleCheckpoint, RequestTooLarge, bounded_bundles, limit_bedrock_call,
                            review_bundles, review_deadline)
from review_dependencies import changed_unpinned_dependencies
from review_diff import added_lines, complete_file_additions
from review_notes import with_domain_notes
from review_roslyn import with_roslyn_notes
from review_scope import ReviewScope
from review_secrets import SecretRedactor


SHA = re.compile(r"[0-9a-f]{40}")
DIFF_BLOCK = re.compile(r"(?ms)^<diff>\r?\n(?P<patch>.*?)\r?\n</diff>(?=\r?$)")
NATIVE_DIFF_MIN_LINES = 10_000
RETRYABLE_BEDROCK_CODES = {"InternalServerException", "ModelTimeoutException",
                           "ServiceUnavailableException", "ThrottlingException"}
RETRYABLE_BEDROCK_HTTP_STATUSES = {408, 429, 500, 502, 503, 504}


class BundleOutputLimit(LLMError, RequestTooLarge):
    pass


def review_diff(prompt):
    blocks = list(DIFF_BLOCK.finditer(prompt))
    return blocks[0] if len(blocks) == 1 else None


def normalize_review_prompt(prompt, normalize, prompt_file=None):
    """Keep unified diff spacing and remove the temporary path from the prompt metadata."""
    block = review_diff(prompt)
    if block is None:
        return normalize(prompt)

    before, after = prompt[:block.start()], prompt[block.end():]
    if prompt_file:
        marker = re.escape(f"[Custom context loaded from {prompt_file}]")
        line = re.compile(rf"(?m)^{marker}(?=\r?$)")
        before = line.sub("[Custom context loaded]", before)
        after = line.sub("[Custom context loaded]", after)
    sections = (normalize(before), block.group(), normalize(after))
    return "\n\n".join(section for section in sections if section)


def build_pinned_diff(git_blobs, base, source, file_path, original_path, old_lines, new_lines):
    """Use Git for large files, where difflib can spend minutes matching repeated lines."""
    if file_path != original_path or max(len(old_lines), len(new_lines)) < NATIVE_DIFF_MIN_LINES:
        return None
    diff = git_blobs.unified_diff(base, source, file_path)
    if diff is None:
        return None
    _, marker, hunks = diff.partition("\n@@ ")
    if not marker:
        return None
    return [f"diff --git a{file_path} b{file_path}", f"--- a{file_path}", f"+++ b{file_path}",
            *("@@ " + hunks).split("\n")]


def read_change_pages(get_page, path, api_version=None):
    """Follow Azure DevOps' nextSkip/nextTop continuation to the common-commit diff."""
    entries = []
    skip, top = 0, 100
    while True:
        page = get_page(path, params={"$skip": skip, "$top": top, "$compareTo": 0}, api_version=api_version)
        changes = page.get("changeEntries")
        if not isinstance(changes, list):
            raise TFSError("Azure DevOps returned an invalid iteration changes page.")
        entries.extend(changes)
        next_skip, next_top = page.get("nextSkip", 0), page.get("nextTop", 0)
        if next_skip == 0 and next_top == 0:
            return entries
        if (type(next_skip) is not int or type(next_top) is not int or
                not changes or next_skip <= skip or not 1 <= next_top <= 2000):
            raise TFSError("Azure DevOps returned an invalid iteration changes continuation.")
        skip, top = next_skip, next_top


def structured_bedrock_response(body):
    try:
        parts = body["output"]["message"]["content"]
        model_text = "\n".join(part["text"] for part in parts if part.get("text"))
        parsed = json.loads(LLMClient._extract_json_block(None, model_text))
        return (
            body.get("stopReason") == "end_turn"
            and isinstance(parsed.get("summary"), str)
            and isinstance(parsed.get("comments"), list)
            and all(isinstance(item.get("comment"), str) for item in parsed["comments"])
        )
    except (AttributeError, KeyError, TypeError, ValueError):
        return False


def retryable_bedrock_response(body):
    if not isinstance(body, dict):
        return True
    if body.get("stopReason") == "max_tokens":
        raise BundleOutputLimit("Bedrock did not return a complete, structured review for the bundle.")
    return (body.get("stopReason") in (None, "end_turn", "max_tokens", "malformed_model_output")
            and not structured_bedrock_response(body))


def retryable_bedrock_http_response(response):
    if not response.ok:
        if response.status_code == 413:
            raise RequestTooLarge()
        return response.status_code in RETRYABLE_BEDROCK_HTTP_STATUSES
    try:
        return retryable_bedrock_response(response.json())
    except ValueError:
        return True


def retry_bedrock(operation, should_retry_response, on_retry):
    """Retry one recoverable failure for the current bundle."""
    try:
        response = operation()
    except ClientError as error:
        details = error.response.get("Error", {})
        if details.get("Code") == "ValidationException" and re.search(
                r"input (?:is )?too long|input (?:token|length) limit|maximum context length",
                details.get("Message", ""), re.IGNORECASE):
            raise RequestTooLarge() from error
        if details.get("Code") not in RETRYABLE_BEDROCK_CODES:
            raise
    except (ReadTimeoutError, requests.exceptions.ReadTimeout) as error:
        raise RequestTooLarge() from error
    except (ConnectionClosedError, EndpointConnectionError,
            requests.exceptions.ConnectionError, requests.exceptions.Timeout):
        pass
    else:
        if not should_retry_response(response):
            return response

    on_retry()
    sleep(1)
    return operation()


def main():
    collection = os.environ["CMF_PR_AI_COLLECTION"].rstrip("/")
    project = os.environ["CMF_PR_AI_PROJECT"]
    repository = os.environ["CMF_PR_AI_REPOSITORY"]
    token = os.environ["CMF_PR_AI_TOKEN"]
    scheme = os.environ["CMF_PR_AI_TOKEN_SCHEME"]
    pr_id = int(os.environ["CMF_PR_AI_PR"])
    iteration_id = int(os.environ["CMF_PR_AI_ITERATION"])
    base = os.environ["CMF_PR_AI_BASE"].lower()
    source = os.environ["CMF_PR_AI_SOURCE"].lower()
    scope = ReviewScope.from_environment()
    deadline = review_deadline()
    redactor = SecretRedactor()
    dependencies = []
    address = urlsplit(collection)
    if (address.scheme != "https" or not address.hostname or address.username is not None
            or address.query or address.fragment or scheme.lower() not in ("basic", "bearer")):
        raise ValueError("Managed Azure Repos review requires HTTPS and Basic or Bearer authentication.")
    if pr_id <= 0 or iteration_id <= 0 or not SHA.fullmatch(base) or not SHA.fullmatch(source):
        raise ValueError("Managed Azure Repos review requires a pinned PR iteration.")

    pr_path = f"git/repositories/{repository}/pullrequests/{pr_id}"
    iterations_path = pr_path + "/iterations"
    changes_path = f"{iterations_path}/{iteration_id}/changes"
    original_post = requests.post
    original_sdk_call = BaseClient._make_api_call
    original_format = ReviewFormatter.format_structured_comments
    original_normalize = llm_client._normalize_prompt_spacing
    original_truncate = ai_review.GitUtils.truncate_diff_per_file
    original_build_diff = tfs_client.format_unified_diff_with_context
    changed_paths = set()
    added_paths = set()
    excluded_paths = set()
    paths_without_additions = set()
    read_paths = set()
    failed_paths = set()
    expected = {}
    submitted = {}
    covered = {}
    coverage_lock = Lock()
    reported = False
    truncated = False
    bundle_failed = False
    prompt_file = None
    checkpoint = BundleCheckpoint(os.environ.get("CMF_PR_AI_BUNDLE_CACHE"),
                                  [collection, project, repository, pr_id, iteration_id, base, source],
                                  structured_bedrock_response)

    class PinnedAzureClient(TFSClient):
        def __init__(self, config):
            config.tfs_base_url = collection
            config.tfs_project = project
            config.tfs_repository = repository
            config.tfs_pat = token if scheme.lower() == "basic" else "pipeline-job-token"
            config.tfs_verify_ssl = True
            config.dry_run = True
            config.auto_post_comments = False
            config.debug_dump = False
            super().__init__(config)
            self.branches = {}
            self.changes = None

        @property
        def session(self):
            session = super().session
            if scheme.lower() == "bearer":
                session.headers["Authorization"] = "Bearer " + token
            return session

        def _api_url(self, path, api_version=None):
            separator = "&" if "?" in path else "?"
            return (f"{collection}/{quote(project, safe='')}/_apis/{path}"
                    f"{separator}api-version={api_version or self.API_VERSION}")

        def _get(self, path, params=None, api_version=None):
            if path == changes_path:
                if self.changes is None:
                    entries = read_change_pages(super()._get, path, "7.1")
                    paths = set()
                    for entry in entries:
                        item = entry.get("item") or {}
                        if not item.get("isFolder"):
                            name = item.get("path") or entry.get("originalPath")
                            if not name or name.lstrip("/") in paths:
                                raise TFSError("Azure DevOps returned an invalid or repeated PR path.")
                            paths.add(name.lstrip("/"))
                    changed_paths.update(paths)
                    print(f"CMF_PR_AI_PROGRESS: Preparing the diff for {len(paths)} changed files.",
                          file=sys.stderr, flush=True)
                    self.changes = []
                    for entry in entries:
                        item = entry.get("item") or {}
                        if item.get("isFolder"):
                            continue
                        name = (item.get("path") or entry["originalPath"]).lstrip("/")
                        original = entry.get("originalPath")
                        if not scope.includes(name) or (original and not scope.includes(original)):
                            excluded_paths.add(name)
                        elif entry.get("changeType") == "delete":
                            paths_without_additions.add(name)
                        else:
                            if entry.get("changeType") == "add":
                                added_paths.add(name)
                            self.changes.append(entry)
                return {"changeEntries": self.changes}
            result = super()._get(path, params=params, api_version=api_version)
            if path == pr_path:
                self.branches = {
                    result["sourceRefName"].removeprefix("refs/heads/"): source,
                    result["targetRefName"].removeprefix("refs/heads/"): base,
                }
                if len(self.branches) != 2:
                    raise TFSError("Azure DevOps returned ambiguous PR branches.")
            if path == iterations_path:
                iteration = next((item for item in result.get("value", []) if item.get("id") == iteration_id), {})
                if (iteration.get("sourceRefCommit", {}).get("commitId", "").lower() != source or
                        iteration.get("commonRefCommit", {}).get("commitId", "").lower() != base):
                    raise TFSError("Azure DevOps did not return the pinned PR iteration.")
                return {"value": [iteration]}
            return result

        def _get_file_content(self, repository, file_path, version="", version_type="branch"):
            if not scope.includes(file_path):
                raise TFSError("The requested AI context file is excluded.")
            commit = self.branches.get(version.removeprefix("refs/heads/")) if version_type == "branch" else version
            try:
                if commit not in (base, source):
                    raise TFSError("The PR file request did not match a pinned commit.")
                local = git_blobs.read(commit, file_path)
                content = local if local is not None else super()._get_file_content(
                    repository, file_path, version=commit, version_type="commit")
                read_paths.add((commit, file_path.lstrip("/")))
                return content
            except TFSError:
                failed_paths.add(file_path.lstrip("/"))
                raise

        def _build_unified_diff_part(self, repository, file_path, original_path, *args, **kwargs):
            part = super()._build_unified_diff_part(repository, file_path, original_path, *args, **kwargs)
            if original_path.lstrip("/") in failed_paths:
                failed_paths.add(file_path.lstrip("/"))
            return part

        def get_pull_request_diff(self, *args, **kwargs):
            diff = redactor.redact_diff(super().get_pull_request_diff(*args, **kwargs))
            files = complete_file_additions(diff)
            expected.update({path: lines for path, lines in files.items()
                             if lines and path in changed_paths and path not in failed_paths})
            if os.environ.get("CMF_PR_AI_ACTIONABLE_FINDINGS") == "1":
                def read_file(path):
                    try:
                        return self._get_file_content(repository, "/" + path, source, version_type="commit")
                    except TFSError:
                        return None

                dependencies[:] = changed_unpinned_dependencies(expected, read_file)
            return diff

    def track_coverage(payload, reviewed):
        if not expected:
            return
        try:
            prompt = payload["messages"][0]["content"][0]["text"]
            block = review_diff(prompt)
            files = complete_file_additions(block.group("patch")) if block else None
            if files is not None:
                matched = {path: lines.keys() for path, lines in files.items() if lines and path in expected
                           and all(expected[path].get(line) == value for line, value in lines.items())}
                with coverage_lock:
                    for path, lines in matched.items():
                        submitted.setdefault(path, set()).update(lines)
                        if reviewed:
                            covered.setdefault(path, set()).update(lines)
        except (AttributeError, IndexError, KeyError, TypeError, ValueError):
            pass

    def record_review(payload, response):
        reviewed = structured_bedrock_response(response)
        track_coverage(payload, reviewed)
        if isinstance(response, dict) and response.get("stopReason") == "max_tokens":
            raise BundleOutputLimit("Bedrock did not return a complete, structured review for the bundle.")
        if not reviewed:
            raise LLMError("Bedrock did not return a complete, structured review for the bundle.")

    def track_bedrock_request(url, *args, **kwargs):
        address = urlsplit(url)
        host = address.hostname or ""
        if not (host.startswith("bedrock-runtime.") and host.endswith(".amazonaws.com")
                and address.path.endswith("/converse")):
            return original_post(url, *args, **kwargs)
        payload = kwargs["json"] if "json" in kwargs else json.loads(kwargs["data"])
        response = None

        def request():
            remaining = 90 if deadline is None else deadline - monotonic()
            if remaining <= 1:
                raise LLMError("The review time budget was exhausted.")
            options = kwargs | {"timeout": (min(10, remaining), min(90, remaining))}
            track_coverage(payload, False)
            return original_post(url, *args, **options)

        def send():
            nonlocal response
            response = retry_bedrock(request, retryable_bedrock_http_response, checkpoint.record_retry)
            try:
                return response.json() if response.ok else None
            except ValueError:
                return None

        body = checkpoint.review(payload, send, host)
        if response is not None and not response.ok:
            return response
        record_review(payload, body)
        if response is None:
            response = requests.Response()
            response.status_code = 200
            response.headers["Content-Type"] = "application/json"
            response._content = json.dumps(body).encode("utf-8")
        return response

    def track_sdk_request(client, operation_name, api_params):
        if operation_name != "Converse" or client.meta.service_model.service_name != "bedrock-runtime":
            return original_sdk_call(client, operation_name, api_params)
        def request():
            if deadline is not None and monotonic() >= deadline:
                raise LLMError("The review time budget was exhausted.")
            track_coverage(api_params, False)
            return original_sdk_call(client, operation_name, api_params)

        response = checkpoint.review(
            api_params,
            lambda: retry_bedrock(request, retryable_bedrock_response, checkpoint.record_retry),
            getattr(client.meta, "region_name", None),
        )
        record_review(api_params, response)
        return response

    def track_truncation(client, *args, **kwargs):
        nonlocal truncated
        diff, was_truncated = original_truncate(client, *args, **kwargs)
        truncated |= was_truncated
        return diff, was_truncated

    def format_diff(file_path, original_path, old_lines, new_lines, **kwargs):
        local = build_pinned_diff(git_blobs, base, source, file_path, original_path, old_lines, new_lines)
        part = local if local is not None else original_build_diff(file_path, original_path, old_lines, new_lines, **kwargs)
        name = file_path.lstrip("/")
        verified = (source, name) in read_paths and (
            name in added_paths or (base, original_path.lstrip("/")) in read_paths)
        if verified and (old_lines == new_lines or complete_file_additions("\n".join(part)).get(name) == {}):
            paths_without_additions.add(name)
        return part

    def mark_bundle_failure():
        nonlocal bundle_failed
        bundle_failed = True

    def mark_omission():
        nonlocal truncated
        truncated = True

    def execute_review(llm, bundles, context, full_code_scan=False):
        nonlocal prompt_file
        prompt_file = llm.config.custom_prompt_file
        summarize = ai_review.GitUtils(validate=False).get_changed_files_summary
        planned = list(bounded_bundles(bundles, added_lines, summarize, mark_omission))
        return review_bundles(original_execute, llm, planned, context, full_code_scan,
                              on_failure=mark_bundle_failure, summarize=summarize, deadline=deadline)

    def with_coverage(result):
        submitted_files = sum(len(lines) == len(expected[path]) for path, lines in submitted.items())
        reviewed_paths = {path for path, lines in covered.items() if len(lines) == len(expected[path])}
        without_additions = paths_without_additions.intersection(changed_paths) - failed_paths - expected.keys()
        complete = (bool(changed_paths) and not truncated and not bundle_failed and
                    changed_paths == reviewed_paths | excluded_paths | without_additions)
        result["schemaVersion"] = 1
        result["tool"] = "ai-code-review"
        result["status"] = "failed" if bundle_failed else "complete" if complete else "partial"
        result["warnings"] = []
        if bundle_failed:
            result["warnings"].append("bundle-execution-failed")
        if truncated:
            result["warnings"].append("truncated-diff")
        result["complete"] = complete
        if dependencies:
            result["unpinnedDependencies"] = dependencies
        result["coverage"] = {
            "iteration": iteration_id, "changedFiles": len(changed_paths),
            "reviewableFiles": len(expected), "submittedFiles": submitted_files, "reviewedFiles": len(reviewed_paths),
            "excludedFiles": len(excluded_paths), "filesWithoutAdditions": len(without_additions),
            "reviewedPaths": sorted(reviewed_paths),
        }
        return json.dumps(redactor.report(result), indent=2, ensure_ascii=False)

    def format_review(formatter, comments, summary=""):
        nonlocal reported
        formatted = original_format(formatter, comments, summary)
        if formatter.output_format != "json":
            return formatted
        reported = True
        return with_coverage(json.loads(formatted))

    original_execute = ai_review._execute_bundled_review
    with (GitBlobs() as git_blobs,
          patch.object(tfs_client, "TFSClient", PinnedAzureClient),
          patch.object(tfs_client, "format_unified_diff_with_context", format_diff),
          patch.object(llm_client, "_normalize_prompt_spacing",
                       lambda text: normalize_review_prompt(text, original_normalize, prompt_file)),
          patch.object(requests, "post", redactor.guard_http(track_bedrock_request)),
          patch.object(BaseClient, "_make_api_call", redactor.guard_sdk(track_sdk_request)),
          patch.object(LLMClient, "_call_bedrock", limit_bedrock_call(LLMClient._call_bedrock)),
          patch.object(LLMClient, "review_pr", with_roslyn_notes(with_domain_notes(LLMClient.review_pr))),
          patch.object(ai_review, "_execute_bundled_review", execute_review),
          patch.object(ai_review.GitUtils, "truncate_diff_per_file", track_truncation),
          patch.object(ReviewFormatter, "format_structured_comments", format_review)):
        exit_code = ai_review.main()
    print(f"CMF_PR_AI_PROGRESS: Requested {checkpoint.requested} bundles from Bedrock. Reused {checkpoint.reused} cached bundles.",
          file=sys.stderr, flush=True)
    if checkpoint.retried:
        print(f"CMF_PR_AI_PROGRESS: Retried {checkpoint.retried} failed bundles.", file=sys.stderr, flush=True)
    if exit_code == 0 and not reported:
        print(with_coverage({"comments": []}))
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
