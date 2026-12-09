"""Read post-image paths and line text from a unified review diff."""

import re
from src.context_extractor import XML_CONTEXT_END_TAGS, XML_CONTEXT_START_TAGS

HUNK = re.compile(r"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@")
CONTEXT_STARTS = tuple(tag + " " for tag in XML_CONTEXT_START_TAGS)


def added_lines(diff, *, allow_clipped=False):
    """Return post-image line numbers and text for each file in a unified diff."""
    files = {}
    path = None
    remaining = 0
    in_context = False
    for line in diff.replace("\r\n", "\n").split("\n"):
        if in_context:
            if line.strip() in XML_CONTEXT_END_TAGS:
                in_context = False
            continue
        if not remaining and line.startswith(CONTEXT_STARTS):
            in_context = True
            continue
        if line.startswith("diff --git "):
            if remaining:
                return None
            path = None
        elif remaining > 0 and line[:1] in (" ", "+"):
            if line.startswith("+"):
                files[path][number] = line[1:]
            number += 1
            remaining -= 1
        elif remaining > 0 and line[:1] in ("-", "\\"):
            continue
        elif line.startswith("+++ b/"):
            path = line[6:].removesuffix("\t").lstrip("/")
            if not path or path in files:
                return None
            files[path] = {}
        elif path is not None and (hunk := HUNK.match(line)):
            if remaining:
                return None
            number = int(hunk[1])
            remaining = int(hunk[2]) if hunk[2] is not None else 1
    return files if allow_clipped or (remaining == 0 and not in_context) else None


def complete_file_additions(diff):
    """Keep independently valid files when one section of a bundle is incomplete."""
    parsed = added_lines(diff)
    if parsed is not None:
        return parsed

    files = {}
    repeated = set()
    for section in re.split(r"(?m)(?=^diff --git )", diff):
        for path, lines in (added_lines(section) or {}).items():
            if path in files:
                repeated.add(path)
            files[path] = lines
    return {path: lines for path, lines in files.items() if path not in repeated}
