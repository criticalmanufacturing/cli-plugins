"""File scope shared by the local Git and Azure Repos reviews."""

import json
import os
from pathlib import PurePosixPath


_BINARY_EXTENSIONS = frozenset({
    ".7z", ".bmp", ".dll", ".docx", ".exe", ".gif", ".gz", ".ico", ".jar",
    ".jpeg", ".jpg", ".mp3", ".mp4", ".nupkg", ".pdf", ".png", ".pptx",
    ".rar", ".tar", ".tgz", ".tif", ".tiff", ".webp", ".woff", ".woff2", ".xlsx", ".zip",
})


def is_binary_path(path):
    return PurePosixPath(path.replace("\\", "/")).suffix.lower() in _BINARY_EXTENSIONS


class ReviewScope:
    def __init__(self, exclusions=()):
        self._rules = [
            (tuple(rule.rstrip("/").casefold().split("/")), rule.endswith("/"))
            for rule in exclusions
        ]

    @classmethod
    def from_environment(cls):
        return cls(json.loads(os.environ.get("CMF_PR_AI_EXCLUDE_PATHS", "[]")))

    def includes(self, path):
        if is_binary_path(path):
            return False

        parts = tuple(path.replace("\\", "/").strip("/").casefold().split("/"))
        for rule, is_directory in self._rules:
            if is_directory:
                directories = parts[:-1]
                matching_directory = rule[0] in directories if len(rule) == 1 else directories[:len(rule)] == rule
                if matching_directory:
                    return False
            elif (parts[-1:] if len(rule) == 1 else parts) == rule:
                return False
        return True


def preview(paths, central, project):
    """Classify paths before reading any diff content or contacting the model."""
    for path in paths:
        if is_binary_path(path):
            decision = "binary"
        elif not central.includes(path):
            decision = "central"
        elif not project.includes(path):
            decision = "project"
        else:
            decision = "candidate"
        yield {"path": path, "decision": decision}


if __name__ == "__main__":
    import sys

    with open(sys.argv[1], encoding="utf-8-sig") as source:
        paths = (line.rstrip("\r\n") for line in source if line.strip())
        local = ReviewScope(json.loads(os.environ["CMF_PR_AI_PROJECT_EXCLUSIONS"]))
        print(json.dumps(list(preview(paths, ReviewScope.from_environment(), local)), indent=2))
