"""Attach the installed policy's domain notes only to matching review bundles."""

import json
import os
import re
from pathlib import PurePosixPath


DOMAINS = ("dee", "orchestration", "deployment")
DEPLOYMENT_ROOTS = {"builds", ".azuredevops", ".devcontainer", "environmentconfigs", "deployment"}
DEPLOYMENT_FILES = {"cmfpackage.json", "deploymentpackage.xml", "repositories.json", "dockerfile"}


def domains_for_path(path):
    p = PurePosixPath(path.replace("\\", "/").lower())
    segments = set(p.parts)
    if p.suffix == ".cs":
        if segments & {"dees", "processrules", "actions"}:
            yield "dee"
        if any("orchestration" in part or re.search(r"(?:^|\.)services$", part) for part in p.parts[:-1]):
            yield "orchestration"
    if (segments & DEPLOYMENT_ROOTS or ".github/workflows/" in p.as_posix() or
            p.name in DEPLOYMENT_FILES or p.name.startswith(("dockerfile.", "docker-compose.", "compose."))):
        yield "deployment"


def with_domain_notes(review):
    notes = json.loads(os.environ.get("CMF_PR_AI_DOMAIN_NOTES") or "{}")
    if not notes:
        return review

    def apply(client, diff, files_summary, context="", full_code_scan=False):
        domains = {domain for file in files_summary if isinstance(file.get("file"), str)
                   for domain in domains_for_path(file["file"])}
        selected = [notes[domain] for domain in DOMAINS if domain in domains and domain in notes]
        if selected:
            context = "\n\n".join(filter(None, (context, "CMF domain contracts:\n- " + "\n- ".join(selected))))
        return review(client, diff, files_summary, context=context, full_code_scan=full_code_scan)

    return apply
