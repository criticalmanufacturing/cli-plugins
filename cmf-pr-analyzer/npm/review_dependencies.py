"""Verify floating executable npm packages in changed MCP launcher definitions."""

import json
import re
from collections import Counter
from pathlib import PurePosixPath


PACKAGE = re.compile(r"(?:@[a-z0-9._-]+/)?[a-z0-9._-]+(?:@[a-z0-9.^~*+<>=| -]+)?", re.I)
EXACT_VERSION = re.compile(r"\d+\.\d+\.\d+(?:-[a-z0-9.-]+)?(?:\+[a-z0-9.-]+)?", re.I)
STRING = re.compile(r'"(?:[^"\\]|\\.)*"')


def launcher_packages(server):
    if not isinstance(server, dict) or not isinstance(server.get("command"), str):
        return []
    command = PurePosixPath(server["command"].replace("\\", "/")).stem.lower()
    args = server.get("args")
    if not isinstance(args, list) or not all(isinstance(arg, str) for arg in args):
        return []
    if command == "npm" and args and args[0] == "exec":
        args = args[1:]
    elif command != "npx":
        return []
    if "--no-install" in args:
        return []

    packages = []
    rest = iter(args)
    for arg in rest:
        if arg in ("-y", "--yes", "-q", "--quiet"):
            continue
        if arg == "--registry":
            next(rest, "")
            continue
        if arg.startswith("--registry="):
            continue
        if arg in ("-p", "--package"):
            packages.append(next(rest, ""))
        elif arg.startswith("--package="):
            packages.append(arg.split("=", 1)[1])
        elif arg == "--":
            return packages or [next(rest, "")]
        elif arg.startswith("-"):
            return []
        else:
            return packages or [arg]
    return packages


def package_tokens(line):
    for match in STRING.finditer(line):
        try:
            value = json.loads(match[0])
        except ValueError:
            continue
        yield value.removeprefix("--package=")


def changed_unpinned_dependencies(added_files, read_file):
    results = []
    for path, additions in added_files.items():
        if PurePosixPath(path.lower()).name not in ("mcp.json", ".mcp.json"):
            continue
        contents = read_file(path)
        if contents is None:
            continue
        try:
            source = json.loads(contents.lstrip("\ufeff"))
        except ValueError:
            continue
        if not isinstance(source, dict):
            continue
        servers = source.get("servers", source.get("mcpServers"))
        if not isinstance(servers, dict):
            continue
        launches = Counter(spec for server in servers.values() for spec in launcher_packages(server)
                           if len(spec) <= 256 and PACKAGE.fullmatch(spec)
                           and not EXACT_VERSION.fullmatch(spec.rsplit("@", 1)[-1]))
        if not launches:
            continue
        occurrences = Counter(spec for line in contents.splitlines() for spec in package_tokens(line)
                              if spec in launches)
        # A package repeated outside verified launch arguments has an ambiguous anchor.
        eligible = {spec for spec in launches if launches[spec] == occurrences[spec]}
        for line, text in additions.items():
            results.extend({"file": path, "line": line, "package": spec}
                           for spec in sorted(eligible.intersection(package_tokens(text))))
    return results
