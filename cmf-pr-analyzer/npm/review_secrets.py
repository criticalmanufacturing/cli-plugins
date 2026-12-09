"""Redact credential literals in managed reviews without shifting Git line numbers."""

import html
import json
import re
from bisect import bisect_right
from threading import Lock
from urllib.parse import urlsplit


MASK = "[CMF-REDACTED]"
KEY = (r"(?:[\w.-]*(?:password|passwd|passphrase|api[_.-]?key|access[_.-]?token|"
       r"auth[_.-]?token|bearer[_.-]?token|client[_.-]?secret|secret[_.-]?key|"
       r"private[_.-]?key|secret|token)|pat)")
KEY_NAME = re.compile(KEY, re.I)
QUOTED = r"""(?:"(?:[^"\\\r\n]|\\.)*"|'(?:[^'\\\r\n]|\\.)*')"""
ASSIGNMENT = re.compile(rf'''(?<![\w.-])["']?{KEY}["']?\s*(?:=|:)\s*(?P<value>{QUOTED})''', re.I)
CONFIG = re.compile(rf"(?im)^[ \t+\-]*(?:export[ \t]+)?{KEY}[ \t]*[=:][ \t]*(?P<value>[^\s#'\",;<>]+)(?=[ \t]*(?:#|\r?$))")
CONNECTION = re.compile(rf'''(?i)[;?&](?:{KEY}|pwd)\s*=\s*(?P<value>[^;&'"\r\n]+)(?=[;&'"])''')
URL_PASSWORD = re.compile(r"(?i)\bhttps?://[^:/@\s]+:(?P<value>[^/@\s]+)@")
TAG = re.compile(rf'''<[A-Za-z](?:[^<>"']|{QUOTED}){{0,4096}}>''')
ATTRIBUTE = re.compile(rf"([\w:.-]+)\s*=\s*({QUOTED})")
XML_ELEMENT = re.compile(rf"<(?P<key>{KEY})\b[^<>]*>(?P<value>[^<>\r\n]+)</(?P=key)\s*>", re.I)
TOKEN = re.compile(
    r"(?<![\w])(?:ABSK[A-Za-z0-9+/=]{32,}|(?:AKIA|ASIA)[A-Z0-9]{16}|"
    r"github_pat_[A-Za-z0-9_]{30,}|gh[pousr]_[A-Za-z0-9]{30,}|"
    r"xox[baprs]-[A-Za-z0-9-]{15,}|(?=[A-Za-z0-9]{84}(?![\w]))"
    r"[A-Za-z0-9]{52,76}AZDO[A-Za-z0-9]+)(?![\w])"
)
AUTHORIZATION = re.compile(r"(?i)\bauthorization[\s\"']*[:=][\s\"']*(?:bearer|basic) +([A-Za-z0-9._+~/=-]{8,})")
PEM = re.compile(r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?"
                 r"(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|(?=\Z))")
HUNK = re.compile(r"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")
DIFF_HEADERS = ("diff --git ", "--- ", "+++ ", "@@ ", "index ", "\\ No newline")


def literal(value):
    value = value.strip()
    return bool(value) and not re.fullmatch(
        r"(?i)\[CMF-REDACTED\]|\$\{[^}]*\}|\$\([^)]*\)|\{\{[^}]*\}\}|"
        r"\$env:\w+|\$\w+|%\w+%|<[^>]*>|\*+|null|none|true|false", value)


def spans(text):
    for matcher in (TOKEN, PEM):
        yield from (match.span() for match in matcher.finditer(text))
    for match in AUTHORIZATION.finditer(text):
        yield match.span(1)
    for pattern in (ASSIGNMENT, CONFIG, CONNECTION, URL_PASSWORD, XML_ELEMENT):
        for match in pattern.finditer(text):
            start, end = match.span("value")
            if pattern is ASSIGNMENT:
                start, end = start + 1, end - 1
            if literal(html.unescape(text[start:end])):
                yield start, end
    for tag in TAG.finditer(text):
        attrs = {item[1].lower(): item for item in ATTRIBUTE.finditer(tag[0])}
        name = attrs.get("name") or attrs.get("key")
        value = attrs.get("value")
        if name and value and KEY_NAME.fullmatch(name[2][1:-1]) and literal(html.unescape(value[2][1:-1])):
            yield tag.start() + value.start(2) + 1, tag.start() + value.end(2) - 1


def merged(ranges):
    result = []
    for start, stop in sorted(ranges):
        if result and start < result[-1][1]:
            result[-1] = (result[-1][0], max(result[-1][1], stop))
        else:
            result.append((start, stop))
    return result


def replace_spans(text, ranges):
    parts = []
    end = 0
    for start, stop in merged(ranges):
        parts.extend((text[end:start], re.sub(r"[^\r\n]+", MASK, text[start:stop])))
        end = stop
    return "".join(parts) + text[end:]


class SecretRedactor:
    def __init__(self):
        self._values = set()
        self._locations = set()
        self._lock = Lock()

    def remember(self, text):
        values = {text, html.unescape(text)}
        try:
            values.add(json.loads('"' + text + '"'))
        except ValueError:
            pass
        # Very short values are masked at the recognised credential, but are
        # too ambiguous to replace across unrelated prose or source code.
        with self._lock:
            self._values.update(value for value in values if len(value) >= 4 and MASK not in value)

    def mask_known(self, text):
        with self._lock:
            values = sorted(self._values, key=lambda value: (-len(value), value))
        if not values:
            return text
        # Do not let a short credential matching part of our own marker alter it.
        pattern = "|".join(re.escape(value) for value in (MASK, *values))
        return re.sub(pattern, lambda match: MASK, text)

    def redact_text(self, text):
        matches = list(spans(text))
        for start, stop in matches:
            self.remember(text[start:stop])
        return self.mask_known(replace_spans(text, matches))

    def redact_diff(self, diff):
        lines = diff.split("\n")
        edits = {}
        body_lines = set()

        def scan(path, image, prefix):
            if not image:
                return
            starts = []
            offset = 0
            for index, _, body in image:
                starts.append(offset)
                offset += len(body) + 1
                edits.setdefault(index, [])
            content = "\n".join(body for _, _, body in image)
            for start, stop in spans(content):
                first = bisect_right(starts, start) - 1
                found_line = None
                for position in range(first, len(image)):
                    origin = starts[position]
                    if origin >= stop:
                        break
                    index, added_line, body = image[position]
                    left, right = max(0, start - origin), min(len(body), stop - origin)
                    if left < right:
                        edits[index].append((left + prefix, right + prefix))
                        self.remember(body[left:right])
                        found_line = found_line or added_line
                if path and found_line:
                    self._locations.add((path, found_line))

        path = None
        old_count = new_count = new_number = 0
        before, after = [], []
        for index, line in enumerate(lines):
            if old_count or new_count:
                prefix, body = line[:1], line[1:]
                if prefix in (" ", "-") and old_count:
                    before.append((index, None, body))
                    body_lines.add(index)
                    old_count -= 1
                if prefix in (" ", "+") and new_count:
                    after.append((index, new_number if prefix == "+" else None, body))
                    body_lines.add(index)
                    new_number += 1
                    new_count -= 1
                if not (old_count or new_count) or prefix not in (" ", "+", "-", "\\"):
                    scan(path, before, 1)
                    scan(path, after, 1)
                    before, after = [], []
                    old_count = new_count = 0
                if prefix in (" ", "+", "-", "\\"):
                    continue
            if line.startswith("diff --git "):
                path = None
            elif line.startswith("+++ b/"):
                path = line[6:].split("\t", 1)[0].rstrip("\r").lstrip("/")
            elif (hunk := HUNK.match(line)):
                before, after = [], []
                old_count = int(hunk[2]) if hunk[2] is not None else 1
                new_count = int(hunk[4]) if hunk[4] is not None else 1
                new_number = int(hunk[3])
        scan(path, before, 1)
        scan(path, after, 1)

        context = []
        for index, line in enumerate(lines):
            if index in body_lines or line.startswith(DIFF_HEADERS):
                scan(None, context, 0)
                context = []
            else:
                context.append((index, None, line))
        scan(None, context, 0)

        for index, line in enumerate(lines):
            if index in edits:
                prefix = 1 if index in body_lines else 0
                masked = replace_spans(line, edits[index])
                lines[index] = masked[:prefix] + self.mask_known(masked[prefix:])
        return "\n".join(lines)

    def report(self, result):
        review = result.get("review", result)
        if isinstance(review.get("summary"), str):
            review["summary"] = self.redact_text(review["summary"])
        for comment in review.get("comments", []):
            if not isinstance(comment, dict):
                continue
            for name in ("comment", "suggestion", "file"):
                if isinstance(comment.get(name), str):
                    comment[name] = self.redact_text(comment[name])
        if self._locations:
            result["redactions"] = [
                {"file": self.mask_known(path), "line": line} for path, line in sorted(self._locations)
            ]
        return result

    def scrub_prompt(self, value):
        if isinstance(value, list):
            return [self.scrub_prompt(item) for item in value]
        if isinstance(value, dict):
            return {name: self.redact_text(item) if name == "text" and isinstance(item, str)
                    else self.scrub_prompt(item) for name, item in value.items()}
        return value

    def guard_sdk(self, send):
        def guarded(client, operation, params):
            if operation in ("Converse", "ConverseStream", "CountTokens") and client.meta.service_model.service_name == "bedrock-runtime":
                params = {name: self.scrub_prompt(value) if name in ("messages", "system", "input") else value
                          for name, value in params.items()}
            return send(client, operation, params)
        return guarded

    def guard_http(self, send):
        def guarded(url, *args, **kwargs):
            address = urlsplit(url)
            host = address.hostname or ""
            if host.startswith("bedrock-runtime.") and host.endswith(".amazonaws.com") and address.path.endswith("/converse"):
                if "json" in kwargs:
                    kwargs["json"] = self.scrub_prompt(kwargs["json"])
                else:
                    kwargs["data"] = json.dumps(self.scrub_prompt(json.loads(kwargs["data"])))
            return send(url, *args, **kwargs)
        return guarded
