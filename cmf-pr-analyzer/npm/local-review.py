"""Run the pinned reviewer on local Git changes with the CMF file scope."""

import json
import os
from pathlib import Path
from unittest.mock import patch

import requests
from botocore.client import BaseClient
from src import ai_review, git_utils
from src.formatter import ReviewFormatter
from src.llm_client import LLMClient

from review_dependencies import changed_unpinned_dependencies
from review_batches import bounded_bundles, limit_bedrock_call, review_bundles, review_deadline
from review_diff import added_lines, complete_file_additions
from review_notes import with_domain_notes
from review_roslyn import with_roslyn_notes
from review_scope import ReviewScope
from review_secrets import SecretRedactor


def main():
    original = git_utils.should_include_file
    original_changes = git_utils.GitUtils.get_local_changed_files
    original_content = git_utils.GitUtils._get_local_file_content
    original_diff = git_utils.GitUtils.get_local_diff
    original_format = ReviewFormatter.format_structured_comments
    original_execute = ai_review._execute_bundled_review
    scope = ReviewScope.from_environment()
    redactor = SecretRedactor()
    dependencies = []
    root = Path.cwd().resolve()
    warnings = set()
    deadline = review_deadline()

    def execute_review(llm, bundles, context, full_code_scan=False):
        summarize = ai_review.GitUtils(validate=False).get_changed_files_summary
        planned = list(bounded_bundles(bundles, added_lines, summarize, lambda: warnings.add("truncated-diff")))
        return review_bundles(original_execute, llm, planned, context, full_code_scan, summarize=summarize,
                              on_failure=lambda: warnings.add("bundle-execution-failed"), deadline=deadline)

    def include_text(path, *args, **kwargs):
        return scope.includes(path) and original(path, *args, **kwargs)

    def scoped_changes(git, *args, **kwargs):
        return [change for change in original_changes(git, *args, **kwargs)
                if scope.includes(change.get("original_path") or change["path"])]

    def scoped_content(git, file_path, *args, **kwargs):
        # Referenced context can include unchanged imports outside the selected diff.
        return original_content(git, file_path, *args, **kwargs) if scope.includes(file_path) else ""

    def local_diff(git, *args, **kwargs):
        diff = redactor.redact_diff(original_diff(git, *args, **kwargs))
        if os.environ.get("CMF_PR_AI_ACTIONABLE_FINDINGS") == "1" and not any(
                kwargs.get(option) for option in ("staged", "to_ref", "commit")):
            def read_file(path):
                try:
                    file = (root / path).resolve()
                    if file.is_relative_to(root):
                        return file.read_text(encoding="utf-8-sig")
                except (OSError, UnicodeError, ValueError):
                    pass
                return None

            dependencies[:] = changed_unpinned_dependencies(complete_file_additions(diff), read_file)
        return diff

    def format_review(formatter, comments, summary=""):
        formatted = original_format(formatter, comments, summary)
        if formatter.output_format != "json":
            return redactor.redact_text(formatted)
        output = json.loads(formatted)
        if warnings:
            output.update(schemaVersion=1, tool="ai-code-review", warnings=sorted(warnings),
                          status="failed" if "bundle-execution-failed" in warnings else "partial")
        if dependencies:
            output["unpinnedDependencies"] = dependencies
        return json.dumps(redactor.report(output), ensure_ascii=False)

    with (patch.object(git_utils, "should_include_file", include_text),
          patch.object(git_utils.GitUtils, "get_local_changed_files", scoped_changes),
          patch.object(git_utils.GitUtils, "_get_local_file_content", scoped_content),
          patch.object(git_utils.GitUtils, "get_local_diff", local_diff),
          patch.object(ai_review, "_execute_bundled_review", execute_review),
          patch.object(LLMClient, "_call_bedrock", limit_bedrock_call(LLMClient._call_bedrock)),
          patch.object(LLMClient, "review_pr", with_roslyn_notes(with_domain_notes(LLMClient.review_pr))),
          patch.object(BaseClient, "_make_api_call", redactor.guard_sdk(BaseClient._make_api_call)),
          patch.object(requests, "post", redactor.guard_http(requests.post)),
          patch.object(ReviewFormatter, "format_structured_comments", format_review)):
        return ai_review.main()


if __name__ == "__main__":
    raise SystemExit(main())
