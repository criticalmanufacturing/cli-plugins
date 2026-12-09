"""Read exact local Git blobs for commits already verified by Azure Repos."""

import os
import subprocess


class GitBlobs:
    def __init__(self, repository_root=None):
        self._repository_root = repository_root
        self._process = None
        self._available = True

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self._close()

    @staticmethod
    def _git_environment():
        environment = dict(os.environ, GIT_NO_LAZY_FETCH="1", GIT_TERMINAL_PROMPT="0")
        for key in ("AWS_BEARER_TOKEN_BEDROCK", "AZURE_DEVOPS_TOKEN", "CMF_PR_AI_TOKEN", "SYSTEM_ACCESSTOKEN"):
            environment.pop(key, None)
        return environment

    def _open(self):
        self._process = subprocess.Popen(
            ["git", "--no-replace-objects", "cat-file", "--batch"],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            cwd=self._repository_root, env=self._git_environment(),
        )

    def unified_diff(self, base, source, path):
        relative = path.lstrip("/")
        if not relative:
            return None
        try:
            result = subprocess.run(
                ["git", "--no-replace-objects", "--literal-pathspecs", "diff",
                 "--no-ext-diff", "--no-textconv", "--no-color", "--no-renames",
                 "--ignore-cr-at-eol", "--unified=5", base, source, "--", relative],
                capture_output=True, check=True, timeout=15, cwd=self._repository_root,
                env=self._git_environment(),
            )
            return result.stdout.decode("utf-8").replace("\r\n", "\n")
        except (OSError, UnicodeDecodeError, subprocess.SubprocessError):
            return None

    def read(self, commit, path):
        relative = path.lstrip("/")
        if not self._available or not relative or any(ch in relative for ch in "\r\n\0"):
            return None

        try:
            if self._process is None:
                self._open()
            pipe = self._process
            pipe.stdin.write(f"{commit}:{relative}\n".encode("utf-8"))
            pipe.stdin.flush()
            header = pipe.stdout.readline().rstrip(b"\n")
            if header.endswith(b" missing"):
                return None

            _, kind, size = header.rsplit(b" ", 2)
            length = int(size)
            content = pipe.stdout.read(length)
            if len(content) != length or pipe.stdout.read(1) != b"\n":
                raise ValueError("Incomplete Git response.")
        except (OSError, ValueError):
            self._available = False
            self._close()
            return None

        if kind != b"blob" or b"\0" in content:
            return None
        try:
            return content.decode("utf-8")
        except UnicodeDecodeError:
            return None

    def _close(self):
        if self._process is None:
            return

        pipe = self._process
        self._process = None
        try:
            pipe.stdin.close()
        except OSError:
            pass
        pipe.stdout.close()
        try:
            pipe.wait(timeout=2)
        except subprocess.TimeoutExpired:
            pipe.kill()
            pipe.wait()
