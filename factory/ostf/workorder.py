"""Immutable, versioned work orders: strict schema, canonical form and SHA-256 binding."""

from __future__ import annotations

import fnmatch
import hashlib
import json
import re
import unicodedata
from pathlib import Path
from typing import Any

from .config import PolicyConfig
from .state import atomic_write_bytes

ID_RE = re.compile(r"^OST-\d{4,6}$")
RISK_LEVELS = ("low", "medium", "high")
_WINDOWS_RESERVED = {"con", "prn", "aux", "nul"} | {f"com{i}" for i in range(1, 10)} | {
    f"lpt{i}" for i in range(1, 10)
}
_SAFE_SEGMENT = re.compile(r"^[A-Za-z0-9._\-+@]+$")
_COMMAND_TEXT = re.compile(r"(?i)/factory")
AGENT_CONFIG_DIRS = {".claude", ".codex", ".gemini", ".agents", ".agent", ".cursor", ".vscode",
                     ".idea", ".windsurf", ".continue", ".aider"}


def text_problem(value: str) -> str | None:
    """Text must be shown to the maintainer exactly as it is hashed: no control or invisible
    formatting characters, and nothing that looks like a factory command."""
    for char in value:
        if char in "\n\t":
            continue
        if unicodedata.category(char) in ("Cc", "Cf", "Co", "Cs", "Zl", "Zp"):
            return f"invisible or control character U+{ord(char):04X}"
    if _COMMAND_TEXT.search(value):
        return "contains '/factory'"
    return None

FIELDS = {
    "work_order": str,
    "source_issue": int,
    "revision": int,
    "title": str,
    "objective": str,
    "scope": list,
    "acceptance_criteria": list,
    "allowed_paths": list,
    "constraints": list,
    "risk_level": str,
    "human_verification": list,
    "allow_dependency_changes": bool,
    "allow_build_changes": bool,
    "desktop_e2e": bool,
}
LIST_LIMITS = {
    "scope": (1, 20),
    "acceptance_criteria": (1, 20),
    "allowed_paths": (1, 20),
    "constraints": (0, 20),
    "human_verification": (0, 10),
}
DEFAULT_CONSTRAINTS = (
    "Follow AGENTS.md and the engineering rules it references.",
    "Use synthetic data only; never add personal race data or credentials.",
    "No new external dependencies, infrastructure or CI changes.",
)


class WorkOrderError(ValueError):
    def __init__(self, problems: list[str]):
        super().__init__("; ".join(problems))
        self.problems = problems


def work_order_id(issue: int) -> str:
    return f"OST-{issue:04d}"


def _nfc(value: Any) -> Any:
    if isinstance(value, str):
        return unicodedata.normalize("NFC", value)
    if isinstance(value, list):
        return [_nfc(v) for v in value]
    if isinstance(value, dict):
        return {k: _nfc(v) for k, v in value.items()}
    return value


def canonical_bytes(work_order: dict[str, Any]) -> bytes:
    return json.dumps(
        _nfc(work_order), sort_keys=True, ensure_ascii=False, separators=(",", ":")
    ).encode("utf-8")


def content_hash(work_order: dict[str, Any]) -> str:
    return hashlib.sha256(canonical_bytes(work_order)).hexdigest()


def path_problem(path: str) -> str | None:
    """Why a repository-relative path is unsafe, or None. Shared with patch validation."""
    if not isinstance(path, str) or not path:
        return "empty path"
    if path != path.strip():
        return "leading or trailing whitespace"
    if "\\" in path:
        return "backslash in path"
    if path.startswith("/") or re.match(r"^[A-Za-z]:", path):
        return "absolute path"
    if any(ord(c) < 32 or ord(c) == 127 for c in path):
        return "control character in path"
    if not path.isascii():
        return "non-ASCII path"
    stripped = path[:-1] if path.endswith("/") else path
    for segment in stripped.split("/"):
        if segment in ("", ".", ".."):
            return "empty, '.' or '..' path segment"
        if segment.lower() == ".git":
            return ".git path segment"
        if not _SAFE_SEGMENT.match(segment):
            return f"unsafe characters in segment {segment!r}"
        if segment.endswith(".") or segment.endswith(" "):
            return "segment ends with a dot or space"
        if segment.split(".", 1)[0].lower() in _WINDOWS_RESERVED:
            return "Windows reserved device name"
    return None


def is_forbidden(path: str, policy: PolicyConfig) -> bool:
    folded = path.lower()
    if any(folded == p.rstrip("/") or folded.startswith(p) for p in policy.forbidden_prefixes):
        return True
    name = folded.rstrip("/").rsplit("/", 1)[-1]
    if name in policy.forbidden_names:
        return True
    # Agent instruction files in any variant (AGENTS.override.md, CLAUDE.local.md, ...).
    if name.endswith(".md") and name.startswith(("agents.", "claude.", "gemini.", "copilot-instructions")):
        return True
    segments = folded.rstrip("/").split("/")
    # Git metadata anywhere: .gitattributes, .gitmodules, .gitignore, .githooks/, .gitleaksignore ...
    if any(segment.startswith(".git") for segment in segments):
        return True
    # Agent and editor configuration at any depth (.claude/settings.json, .agents/skills/, ...).
    if any(segment in AGENT_CONFIG_DIRS for segment in segments):
        return True
    return False


def forbidden_within(prefix: str, policy: PolicyConfig) -> bool:
    """True when a directory scope would contain a forbidden prefix (for example 'docs/')."""
    folded = prefix.lower()
    if not folded.endswith("/"):
        return False
    return any(p.startswith(folded) for p in policy.forbidden_prefixes)


def is_sensitive(path: str, policy: PolicyConfig) -> bool:
    folded = path.lower()
    return any(fnmatch.fnmatchcase(folded, g) for g in policy.sensitive_globs)


def scope_is_sensitive(allowed_paths: list[str], policy: PolicyConfig) -> bool:
    """A scope is sensitive if it names a sensitive path, lies inside a sensitive area, or
    contains one (for example a whole project folder that holds timing code)."""
    for allowed in allowed_paths:
        folded = allowed.lower()
        if is_sensitive(folded, policy) or (folded.endswith("/") and is_sensitive(folded + "x", policy)):
            return True
        if folded.endswith("/"):
            for glob in policy.sensitive_globs:
                literal = glob.split("*", 1)[0]
                # The folder contains the sensitive area, or lies inside an area whose wildcard
                # can match files in it (src/OpenSkiTime.Application/Services/ and *timing*).
                if literal.startswith(folded) or folded.startswith(literal):
                    return True
    return False


def path_allowed(path: str, allowed_paths: list[str]) -> bool:
    folded = path.lower()
    for allowed in allowed_paths:
        a = allowed.lower()
        if a.endswith("/"):
            if folded.startswith(a):
                return True
        elif folded == a:
            return True
    return False


def validate(work_order: Any, policy: PolicyConfig) -> dict[str, Any]:
    """Return the normalized work order or raise WorkOrderError with every problem found."""
    problems: list[str] = []
    if not isinstance(work_order, dict):
        raise WorkOrderError(["work order must be a JSON object"])
    unknown = set(work_order) - set(FIELDS)
    if unknown:
        problems.append(f"unknown fields {sorted(unknown)}")
    wo: dict[str, Any] = {}
    for name, kind in FIELDS.items():
        if name not in work_order:
            if kind is bool:
                wo[name] = False
                continue
            if name in ("constraints", "human_verification"):
                wo[name] = []
                continue
            problems.append(f"missing field {name}")
            continue
        value = work_order[name]
        if kind is int and (not isinstance(value, int) or isinstance(value, bool)):
            problems.append(f"{name} must be an integer")
        elif kind is not int and not isinstance(value, kind):
            problems.append(f"{name} must be {kind.__name__}")
        else:
            wo[name] = _nfc(value)
    if problems:
        raise WorkOrderError(problems)

    if not ID_RE.match(wo["work_order"]):
        problems.append("work_order must look like OST-0042")
    if wo["source_issue"] <= 0:
        problems.append("source_issue must be positive")
    elif wo["work_order"] != work_order_id(wo["source_issue"]):
        problems.append("work_order must match source_issue")
    if wo["revision"] < 1:
        problems.append("revision must be at least 1")
    for name, limit in (("title", 120), ("objective", 2000)):
        text = wo[name].strip()
        if not text or len(text) > limit or any(ord(c) < 32 and c not in "\n\t" for c in text):
            problems.append(f"{name} must be 1..{limit} printable characters")
    if "\n" in wo["title"]:
        problems.append("title must be one line")
    for name in ("title", "objective") + tuple(LIST_LIMITS):
        values = wo[name] if isinstance(wo[name], list) else [wo[name]]
        for value in values:
            problem = text_problem(value) if isinstance(value, str) else None
            if problem:
                problems.append(f"{name}: {problem}")
                break
    for name, (low, high) in LIST_LIMITS.items():
        items = wo[name]
        if not low <= len(items) <= high:
            problems.append(f"{name} must have {low}..{high} items")
        for item in items:
            if not isinstance(item, str) or not item.strip() or len(item) > 500:
                problems.append(f"{name} items must be non-empty strings up to 500 characters")
                break
    if wo["risk_level"] not in RISK_LEVELS:
        problems.append(f"risk_level must be one of {RISK_LEVELS}")

    seen = set()
    for path in wo["allowed_paths"] if isinstance(wo["allowed_paths"], list) else []:
        if not isinstance(path, str):
            continue
        problem = path_problem(path)
        if problem:
            problems.append(f"allowed path {path!r}: {problem}")
            continue
        if path.lower() in seen:
            problems.append(f"allowed path {path!r} is listed twice")
        seen.add(path.lower())
        if is_forbidden(path, policy) or forbidden_within(path, policy):
            problems.append(f"allowed path {path!r} is or contains a factory-protected path")
        if path.endswith("/") and path.count("/") == 1:
            # A top-level directory scope such as 'src/' is too broad for one work order.
            problems.append(f"allowed path {path!r} is too broad; name a project or file")

    if not problems and scope_is_sensitive(wo["allowed_paths"], policy) and wo["risk_level"] != "high":
        problems.append("allowed_paths include a sensitive area; risk_level must be high")
    if problems:
        raise WorkOrderError(problems)
    return wo


def render(work_order: dict[str, Any]) -> str:
    """Human-readable canonical form shown to the maintainer (the hash covers canonical_bytes)."""
    return json.dumps(_nfc(work_order), sort_keys=True, ensure_ascii=False, indent=2)


class WorkOrderStore:
    """Write-once storage. A stored revision can never be replaced with different content."""

    def __init__(self, state_dir: Path):
        self.root = state_dir / "workorders"

    def _path(self, wo_id: str, revision: int) -> Path:
        if not ID_RE.match(wo_id) or revision < 1:
            raise ValueError("invalid work order reference")
        return self.root / wo_id / f"r{revision}.json"

    def save(self, work_order: dict[str, Any]) -> str:
        path = self._path(work_order["work_order"], work_order["revision"])
        data = canonical_bytes(work_order)
        digest = hashlib.sha256(data).hexdigest()
        sidecar = path.with_suffix(".sha256")
        if path.exists():
            if path.read_bytes() != data:
                raise WorkOrderError([f"{path.name} already exists with different content"])
            if not sidecar.exists():  # an earlier save stopped between the two writes
                atomic_write_bytes(sidecar, (digest + "\n").encode())
            return digest
        atomic_write_bytes(path, data)
        atomic_write_bytes(sidecar, (digest + "\n").encode())
        return digest

    def load(self, wo_id: str, revision: int, expected_hash: str | None = None) -> dict[str, Any]:
        path = self._path(wo_id, revision)
        data = path.read_bytes()
        digest = hashlib.sha256(data).hexdigest()
        recorded = path.with_suffix(".sha256").read_text().strip()
        if digest != recorded:
            raise WorkOrderError([f"{wo_id} r{revision}: stored content does not match its hash"])
        if expected_hash is not None and digest != expected_hash:
            raise WorkOrderError([f"{wo_id} r{revision}: hash differs from the approved hash"])
        work_order = json.loads(data.decode("utf-8"))
        if canonical_bytes(work_order) != data:
            raise WorkOrderError([f"{wo_id} r{revision}: stored content is not canonical"])
        return work_order

    def latest_revision(self, wo_id: str) -> int:
        folder = self.root / wo_id
        if not folder.is_dir():
            return 0
        return max((int(p.stem[1:]) for p in folder.glob("r*.json")
                    if re.match(r"^r\d+$", p.stem)), default=0)
