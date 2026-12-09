"""Size limits and opt-in checkpoints for managed Azure PR reviews."""

import hashlib
import json
import os
import re
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor, as_completed
from copy import copy
from functools import cache
from pathlib import Path
from threading import Lock
from time import monotonic

from src.llm_client import LLMClient, LLMError
from src.token_estimator import TokenEstimate

from review_diff import added_lines


MAX_REQUEST_BYTES = 512 * 1024
DIFF_BUDGET = 480 * 1024  # Leave room for the system prompt, file summary and request envelope.
MAX_FILES_PER_BUNDLE = 6
DIFF_TOKEN_BUDGET = 6000
MAX_INPUT_TOKENS = 9000


def encoded(value):
    return json.dumps(value, sort_keys=True, ensure_ascii=True).encode("utf-8")


@cache
def tokenizer():
    try:
        import tiktoken
        return tiktoken.get_encoding("cl100k_base")
    except (ImportError, OSError, ValueError):
        return None


def estimate_tokens(text):
    encoding = tokenizer()
    if encoding is None:
        return len(text.encode("utf-8"))
    # Claude's tokenizer is not exposed by the Bedrock Runtime Opus profile.
    return (len(encoding.encode_ordinary(text)) * 115 + 99) // 100


def review_deadline():
    seconds = os.environ.get("CMF_PR_AI_REVIEW_SECONDS", "")
    return monotonic() + int(seconds) if seconds.isascii() and seconds.isdigit() else None


def limit_bedrock_call(send):
    def bounded(client, system_prompt, user_message):
        if estimate_tokens(system_prompt) + estimate_tokens(user_message) + 32 > MAX_INPUT_TOKENS:
            raise RequestTooLarge()
        return send(client, system_prompt, user_message)
    return bounded


def diff_sections(diff):
    return [section for section in re.split(r"(?m)(?=^diff --git )", diff) if section.strip()]


def split_large_file(section, parse_lines, fits):
    """Keep exact post-image positions when a single file needs multiple requests."""
    for path, additions in (parse_lines(section, allow_clipped=True) or {}).items():
        header = f"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n"
        lines = sorted(additions.items())
        start = 0
        while start < len(lines):
            if not fits(render_hunks(header, lines[start:start + 1])):
                yield None
                start += 1
                continue
            low, high = start + 1, len(lines)
            while low < high:
                middle = (low + high + 1) // 2
                if fits(render_hunks(header, lines[start:middle])):
                    low = middle
                else:
                    high = middle - 1
            yield render_hunks(header, lines[start:low])
            start = low


def render_hunks(header, lines):
    hunks = []
    start = previous = lines[0][0]
    hunk = []
    for number, line in lines:
        if hunk and number != previous + 1:
            hunks.extend([f"@@ -0,0 +{start},{len(hunk)} @@", *hunk])
            start, hunk = number, []
        hunk.append("+" + line)
        previous = number
    hunks.extend([f"@@ -0,0 +{start},{len(hunk)} @@", *hunk])
    return header + "\n".join(hunks)


def bounded_bundles(bundles, parse_lines, summarize, on_omission, budget=DIFF_BUDGET,
                    token_budget=DIFF_TOKEN_BUDGET):
    def fits(bundle):
        return (len(encoded(bundle)) <= budget and
                estimate_tokens(bundle["diff"]) + estimate_tokens(encoded(bundle["files_summary"]).decode()) <= token_budget)

    for bundle in bundles:
        sections = diff_sections(bundle["diff"])
        if len(sections) <= MAX_FILES_PER_BUNDLE and fits(bundle):
            yield bundle
            continue
        pending = []
        for section in sections:
            if not fits(make_bundle([section], summarize)):
                if pending:
                    yield make_bundle(pending, summarize)
                    pending = []
                emitted = False
                for part in split_large_file(section, parse_lines, lambda diff: fits(make_bundle([diff], summarize))):
                    if part is None:
                        on_omission()
                    else:
                        emitted = True
                        yield make_bundle([part], summarize)
                if not emitted:
                    on_omission()
                continue
            if pending and (len(pending) == MAX_FILES_PER_BUNDLE or not fits(make_bundle([*pending, section], summarize))):
                yield make_bundle(pending, summarize)
                pending = []
            pending.append(section)
        if pending:
            yield make_bundle(pending, summarize)


def make_bundle(sections, summarize):
    diff = "\n".join(sections)
    return {"diff": diff, "files_summary": summarize(diff)}


def halve_bundle(bundle, parse_lines, summarize):
    sections = diff_sections(bundle["diff"])
    if len(sections) > 1:
        middle = len(sections) // 2
        return [make_bundle(sections[:middle], summarize), make_bundle(sections[middle:], summarize)]
    for path, additions in (parse_lines(bundle["diff"]) or {}).items():
        if len(additions) > 1:
            header = f"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n"
            lines = sorted(additions.items())
            middle = len(lines) // 2
            return [make_bundle([render_hunks(header, part)], summarize) for part in (lines[:middle], lines[middle:])]
    return []


def review_bundles(original, llm, bundles, context, full_code_scan=False, *, on_failure=None,
                   summarize=None, client_factory=LLMClient, deadline=None):
    count = len(bundles)
    if not count:
        return original(llm, bundles, context, full_code_scan)
    print(f"CMF_PR_AI_PROGRESS: Processing {count} review bundles.", file=sys.stderr, flush=True)

    def review(bundle, depth=0):
        if deadline is not None and monotonic() >= deadline:
            return [], True
        client = client_factory(copy(llm.config))
        try:
            summary, comments = client.review_pr(
                diff=bundle["diff"], files_summary=bundle["files_summary"],
                context=context, full_code_scan=full_code_scan,
            )
            return [(summary, comments, client.last_token_estimate)], False
        except RequestTooLarge:
            parts = halve_bundle(bundle, added_lines, summarize) if summarize is not None and depth < 2 else []
            if not parts:
                return [], True
            print("CMF_PR_AI_PROGRESS: Splitting a review bundle and retrying its parts.", file=sys.stderr, flush=True)
            left, left_failed = review(parts[0], depth + 1)
            right, right_failed = review(parts[1], depth + 1)
            return left + right, left_failed or right_failed
        except LLMError:
            return [], True

    results = [None] * count
    with ThreadPoolExecutor(max_workers=3) as executor:
        tasks = {executor.submit(review, bundle): index for index, bundle in enumerate(bundles)}
        for completed, task in enumerate(as_completed(tasks), 1):
            results[tasks[task]] = task.result()
            if completed % 5 == 0 or completed == count:
                print(f"CMF_PR_AI_PROGRESS: Processed {completed}/{count} review bundles.", file=sys.stderr, flush=True)

    failed = any(failure for _, failure in results)
    if failed and on_failure is not None:
        on_failure()

    summaries, comments, estimates = [], [], []
    for index, (items, _) in enumerate(results, 1):
        for summary, bundle_comments, estimate in items:
            if summary and summary.strip():
                summaries.append(f"**Bundle {index}/{count}:** {summary.strip()}")
            comments.extend(bundle_comments)
            estimates.append(estimate)
    if not failed and estimates and all(estimate is not None and estimate.total_prompt_tokens is not None for estimate in estimates):
        llm.last_token_estimate = TokenEstimate(
            total_prompt_tokens=sum(estimate.total_prompt_tokens for estimate in estimates),
            model=estimates[-1].model, error=None,
        )
    return "\n\n".join(summaries) or "Review completed.", comments


class BundleCheckpoint:
    """Cache only validated model responses, keyed by scope and exact provider input."""

    def __init__(self, directory, scope, is_complete):
        self.directory = Path(directory) if directory else None
        self.scope = scope
        self.is_complete = is_complete
        self.reused = 0
        self.requested = 0
        self.retried = 0
        self.lock = Lock()

    def review(self, request, send, region=None):
        body = encoded(request)
        if len(body) > MAX_REQUEST_BYTES:
            raise RequestTooLarge()
        if self.directory is None:
            return self.send(send)
        key = hashlib.sha256(encoded([1, self.scope, region]) + body).hexdigest()
        path = self.directory / f"{key}.json"
        try:
            saved = json.loads(path.read_text(encoding="utf-8"))
            if saved.get("key") == key and self.is_complete(saved["response"]):
                with self.lock:
                    self.reused += 1
                return saved["response"]
        except (FileNotFoundError, ValueError, AttributeError, KeyError):
            pass

        response = self.send(send)
        if self.is_complete(response):
            payload = {field: response[field] for field in ("output", "stopReason")}
            self.directory.mkdir(mode=0o700, parents=True, exist_ok=True)
            with tempfile.NamedTemporaryFile(mode="wb", delete=False, dir=self.directory) as stream:
                tmp = Path(stream.name)
                try:
                    stream.write(encoded({"key": key, "response": payload}))
                    stream.close()
                    tmp.replace(path)
                finally:
                    tmp.unlink(missing_ok=True)
        return response

    def send(self, operation):
        with self.lock:
            self.requested += 1
        return operation()

    def record_retry(self):
        with self.lock:
            self.retried += 1


class RequestTooLarge(Exception):
    pass
