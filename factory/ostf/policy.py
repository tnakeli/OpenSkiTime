"""Deterministic validation of agent-produced patches before anything is published.

The patch is untrusted data. The parser accepts only the subset of `git diff --binary` output
that a well-behaved agent produces and rejects everything else.
"""

from __future__ import annotations

import dataclasses
import re
from typing import Any

from .config import PolicyConfig
from .redact import SecretMatcher, foreign_emails
from .workorder import is_forbidden, path_allowed, path_problem

_DIFF_HEADER = re.compile(r"^diff --git a/(\S+) b/(\S+)$")
_HUNK = re.compile(r"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")
_MODE = re.compile(r"^[0-7]{6}$")
_BINARY_SIZE = re.compile(r"^(literal|delta) \d+$")
_BASE85 = re.compile(r"^[A-Za-z][0-9A-Za-z!#$%&()*+;<=>?@^_`{|}~-]{1,70}$")
_ALLOWED_HEADER = re.compile(
    r"^(index [0-9a-f]+\.\.[0-9a-f]+( [0-7]{6})?|new file mode \S+|deleted file mode \S+|"
    r"old mode \S+|new mode \S+|similarity index \d+%|dissimilarity index \d+%|"
    r"rename from .+|rename to .+|copy from .+|copy to .+|--- .+|\+\+\+ .+|"
    r"GIT binary patch|Binary files .+ differ)$"
)
DEPENDENCY_FILES = {
    "package.json", "package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml",
    "packages.lock.json", "requirements.txt", "pyproject.toml", "poetry.lock", "pipfile",
    "pipfile.lock", "cargo.toml", "cargo.lock", "go.mod", "go.sum", "paket.dependencies",
    "packages.config",
}
PROJECT_SUFFIXES = (".csproj", ".fsproj", ".vbproj", ".props", ".targets")
# Any changed line that names or versions a reference counts, also inside multi-line elements.
DEPENDENCY_LINE = re.compile(
    r"(?i)(Package|Project)Reference|PackageVersion|<\s*Reference\b|"
    r"\b(Version|VersionOverride|Include|Update)\s*=|"
    r"<\s*/?\s*(Version|VersionOverride|HintPath|PrivateAssets|IncludeAssets|ExcludeAssets|Aliases)\b")
BUILD_SUFFIXES = (".csproj", ".fsproj", ".vbproj", ".props", ".targets", ".sln", ".slnx",
                  ".ruleset", ".editorconfig")
PERSONAL_DATA_FILES = (re.compile(r"(?i)\.ost(-wal|-shm)?$"), re.compile(r"(?i)(^|/)alfp[^/]*\.zip$"),
                       re.compile(r"(?i)(^|/)al\w{4}[^/]*\.csv$"), re.compile(r"(?i)\.(db|sqlite3?)$"))


@dataclasses.dataclass
class FileChange:
    old_path: str
    new_path: str
    status: str = "M"  # A, M, D, R, C
    old_mode: str = ""
    new_mode: str = ""
    binary: bool = False
    added: list[str] = dataclasses.field(default_factory=list)
    removed: list[str] = dataclasses.field(default_factory=list)

    @property
    def paths(self) -> set[str]:
        return {p for p in (self.old_path, self.new_path) if p}


class PatchError(ValueError):
    pass


def parse_patch(text: str) -> list[FileChange]:
    if "\r" in text.replace("\r\n", "\n"):
        raise PatchError("bare carriage return in patch structure")
    lines = text.split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    changes: list[FileChange] = []
    i = 0
    while i < len(lines):
        line = lines[i]
        header = _DIFF_HEADER.match(line)
        if not header:
            raise PatchError(f"unexpected line {i + 1}: expected a 'diff --git' header")
        old, new = header.group(1), header.group(2)
        change = FileChange(old_path=old, new_path=new)
        i += 1
        while i < len(lines) and not lines[i].startswith(("@@", "diff --git ")):
            meta = lines[i]
            if meta == "GIT binary patch":
                change.binary = True
                i += 1
                # Only literal/delta blocks of base85 data may follow; anything else (such as a
                # traditional unified diff that `git apply` would still apply) is malformed.
                while i < len(lines) and not lines[i].startswith("diff --git "):
                    if not (lines[i] == "" or _BINARY_SIZE.match(lines[i]) or _BASE85.match(lines[i])):
                        raise PatchError(f"unexpected line inside a binary patch at line {i + 1}")
                    i += 1
                break
            if not _ALLOWED_HEADER.match(meta):
                raise PatchError(f"unexpected header line {i + 1}")
            if meta.startswith(("rename ", "copy ", "similarity index", "dissimilarity index")):
                raise PatchError(f"renames and copies are not accepted (line {i + 1})")
            if meta.startswith("Binary files"):
                change.binary = True
            elif meta.startswith(("new file mode ", "deleted file mode ", "old mode ", "new mode ")):
                kind, mode = meta.rsplit(" ", 1)
                key = "new_mode" if kind in ("new file mode", "new mode") else "old_mode"
                if getattr(change, key) or (kind in ("new file mode", "deleted file mode")
                                            and change.status in ("A", "D")):
                    raise PatchError(f"conflicting mode headers at line {i + 1}")
                setattr(change, key, mode)
                if kind == "new file mode":
                    change.status = "A"
                elif kind == "deleted file mode":
                    change.status = "D"
            elif meta.startswith("rename from ") or meta.startswith("rename to "):
                change.status = "R"
            elif meta.startswith("copy from ") or meta.startswith("copy to "):
                change.status = "C"
            elif meta.startswith("index ") and len(meta.split()) == 3:
                # `git apply` applies this mode too, so it must agree with every other declaration
                # and may appear only on a plain modification.
                index_mode = meta.split()[2]
                if change.status in ("A", "D") or change.old_mode or change.new_mode:
                    raise PatchError(f"unexpected mode on the index line {i + 1}")
                change.old_mode = change.new_mode = index_mode
            elif meta.startswith("--- ") and meta not in (f"--- a/{old}", "--- /dev/null"):
                raise PatchError(f"'---' path does not match the header at line {i + 1}")
            elif meta.startswith("+++ ") and meta not in (f"+++ b/{new}", "+++ /dev/null"):
                raise PatchError(f"'+++' path does not match the header at line {i + 1}")
            i += 1
        while i < len(lines) and lines[i].startswith("@@"):
            hunk = _HUNK.match(lines[i])
            if not hunk:
                raise PatchError(f"malformed hunk header at line {i + 1}")
            old_left = int(hunk.group(2) or "1")
            new_left = int(hunk.group(4) or "1")
            i += 1
            while old_left > 0 or new_left > 0:
                if i >= len(lines):
                    raise PatchError("patch ends inside a hunk")
                body = lines[i]
                if body.startswith("\\"):
                    i += 1
                    continue
                tag, content = body[:1], body[1:]
                if tag == " " or body == "":
                    old_left -= 1
                    new_left -= 1
                elif tag == "-":
                    old_left -= 1
                    change.removed.append(content)
                elif tag == "+":
                    new_left -= 1
                    change.added.append(content)
                else:
                    raise PatchError(f"unexpected hunk line {i + 1}")
                if old_left < 0 or new_left < 0:
                    raise PatchError(f"hunk line counts do not match at line {i + 1}")
                i += 1
            while i < len(lines) and lines[i].startswith("\\"):
                i += 1
        if change.status == "A":
            change.old_path = ""
        if change.status == "D":
            change.new_path = ""
        changes.append(change)
    return changes


def _path_violations(path: str, wo: dict[str, Any], policy: PolicyConfig) -> list[str]:
    problems = []
    problem = path_problem(path)
    if problem:
        return [f"{path!r}: {problem}"]
    if is_forbidden(path, policy):
        problems.append(f"{path}: factory-protected path")
    elif not path_allowed(path, wo["allowed_paths"]):
        problems.append(f"{path}: outside the approved allowed_paths")
    name = path.rsplit("/", 1)[-1].lower()
    if name in DEPENDENCY_FILES and not wo.get("allow_dependency_changes"):
        problems.append(f"{path}: dependency manifest change is not allowed by the work order")
    if name.endswith(BUILD_SUFFIXES) and not wo.get("allow_build_changes"):
        problems.append(f"{path}: build logic change is not allowed by the work order")
    if any(p.search(path) for p in PERSONAL_DATA_FILES):
        problems.append(f"{path}: file type that holds race or personal data")
    return problems


def validate_patch(text: str, wo: dict[str, Any], policy: PolicyConfig,
                   matcher: SecretMatcher) -> tuple[list[FileChange], list[str]]:
    """Return the parsed changes and every policy violation (empty list = acceptable)."""
    violations: list[str] = []
    if not text.strip():
        return [], ["the patch is empty"]
    size = len(text.encode("utf-8", "surrogatepass"))
    if size > policy.max_patch_bytes:
        return [], [f"patch is {size} bytes; the limit is {policy.max_patch_bytes}"]
    try:
        changes = parse_patch(text)
    except PatchError as error:
        return [], [f"malformed patch: {error}"]
    if len(changes) > policy.max_files:
        violations.append(f"patch changes {len(changes)} files; the limit is {policy.max_files}")
    added_total = sum(len(c.added) for c in changes)
    if added_total > policy.max_added_lines:
        violations.append(f"patch adds {added_total} lines; the limit is {policy.max_added_lines}")
    seen: set[str] = set()
    for change in changes:
        for path in sorted(change.paths):
            if path.lower() in seen and change.status != "R":
                violations.append(f"{path}: appears more than once")
            seen.add(path.lower())
            violations.extend(_path_violations(path, wo, policy))
        for mode in (change.old_mode, change.new_mode):
            if mode and mode not in ("100644", "100755"):
                violations.append(f"{change.new_path or change.old_path}: mode {mode} "
                                  "(symbolic links and submodules are not allowed)")
        if change.new_mode == "100755" or (change.old_mode and change.new_mode
                                           and change.old_mode != change.new_mode):
            violations.append(f"{change.new_path or change.old_path}: file mode change or executable file ({change.old_mode or '-'} -> {change.new_mode or '-'})")
        if change.status == "C":
            violations.append(f"{change.new_path}: copies are not allowed")
        if change.binary:
            ext = (change.new_path or change.old_path).rsplit(".", 1)[-1].lower()
            if change.status == "D":
                pass
            elif ext not in policy.binary_extensions and ext not in (wo.get("allow_binary_extensions") or []):
                violations.append(f"{change.new_path}: binary content is not allowed "
                                  f"(the work order allows: {', '.join(wo.get('allow_binary_extensions') or []) or 'none'})")
        project = (change.new_path or change.old_path).lower()
        if project.endswith(PROJECT_SUFFIXES) and not wo.get("allow_dependency_changes"):
            if any(DEPENDENCY_LINE.search(line) for line in change.added + change.removed):
                violations.append(f"{change.new_path or change.old_path}: changes package or project "
                                  "references")
    added_text = "\n".join(a for c in changes for a in c.added)
    for kind in sorted(set(matcher.find(text))):
        violations.append(f"possible secret in patch ({kind})")
    emails = sorted(set(foreign_emails(added_text, policy.allowed_email_domains)))
    if emails:
        violations.append(f"e-mail addresses outside the allowed example domains: {len(emails)}")
    return changes, violations


def validate_name_status(entries: list[tuple[str, str]], wo: dict[str, Any],
                         policy: PolicyConfig) -> list[str]:
    """Second check on the trusted clone after `git apply` (status, path pairs)."""
    violations = []
    if not entries:
        return ["nothing changed after applying the patch"]
    for status, path in entries:
        if status not in ("A", "M", "D"):
            violations.append(f"{path}: unexpected status {status}")
        violations.extend(_path_violations(path, wo, policy))
    return violations


def touches_prefix(changes: list[FileChange], prefixes: tuple[str, ...]) -> bool:
    return any(p.lower().startswith(prefixes) for c in changes for p in c.paths)
