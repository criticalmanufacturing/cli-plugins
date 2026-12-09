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
