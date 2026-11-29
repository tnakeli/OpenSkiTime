"""Local persistent state: atomic JSON files and a single-instance lock.

Every write goes to a temporary file in the same directory, is flushed and fsynced,
and replaces the target with os.replace, so a crash leaves either the old or the new
content and never a partial file.
"""

from __future__ import annotations

import json
import os
import re
import tempfile
import time
from pathlib import Path
from typing import Any

_ID_RE = re.compile(r"^OST-\d{4,6}$")


def atomic_write_bytes(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".tmp", dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        for attempt in range(5):
            try:
                os.replace(tmp, path)
                break
            except PermissionError:
                # On Windows a reader or a virus scanner can hold the target for a moment.
                if attempt == 4:
                    raise
                time.sleep(0.05 * (attempt + 1))
    except BaseException:
        try:
            os.unlink(tmp)
        except FileNotFoundError:
            pass
        raise


def atomic_write_json(path: Path, value: Any) -> None:
    data = json.dumps(value, indent=2, sort_keys=True, ensure_ascii=False).encode("utf-8")
    atomic_write_bytes(path, data + b"\n")


def read_json(path: Path, default: Any = None) -> Any:
    try:
        with open(path, "rb") as handle:
            return json.loads(handle.read().decode("utf-8"))
    except FileNotFoundError:
        return default


class InstanceLock:
    """Exclusive, non-blocking lock so only one orchestrator acts on a state directory."""

    def __init__(self, path: Path):
        self.path = path
        self._handle = None

    def acquire(self) -> bool:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        handle = open(self.path, "a+b")
        try:
            if os.name == "nt":
                import msvcrt

                handle.seek(0)
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl

                fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            handle.close()
            return False
        self._handle = handle
        return True

    def release(self) -> None:
        if self._handle is None:
            return
        try:
            if os.name == "nt":
                import msvcrt

                self._handle.seek(0)
                msvcrt.locking(self._handle.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                import fcntl

                fcntl.flock(self._handle.fileno(), fcntl.LOCK_UN)
        finally:
            self._handle.close()
            self._handle = None

    def __enter__(self):
        if not self.acquire():
            raise RuntimeError(f"another factory instance holds {self.path}")
        return self

    def __exit__(self, *exc):
        self.release()


class Store:
    """Work order records and global factory state under one state directory."""

    def __init__(self, state_dir: Path):
        self.root = state_dir
        self.root.mkdir(parents=True, exist_ok=True)

    # Work order records -------------------------------------------------------------
    def _record_path(self, wo_id: str) -> Path:
        if not _ID_RE.match(wo_id):
            raise ValueError(f"invalid work order id {wo_id!r}")
        return self.root / "workorders" / wo_id / "record.json"

    def load_record(self, wo_id: str) -> dict[str, Any] | None:
        return read_json(self._record_path(wo_id))

    def save_record(self, record: dict[str, Any]) -> None:
        atomic_write_json(self._record_path(record["work_order"]), record)

    def records(self) -> list[dict[str, Any]]:
        base = self.root / "workorders"
        if not base.is_dir():
            return []
        result = []
        for entry in sorted(base.iterdir()):
            if _ID_RE.match(entry.name):
                record = read_json(entry / "record.json")
                if record is not None:
                    result.append(record)
        return result

    def artifact_path(self, wo_id: str, name: str) -> Path:
        if not re.match(r"^[A-Za-z0-9_.-]+$", name) or name.startswith("."):
            raise ValueError(f"invalid artifact name {name!r}")
        self._record_path(wo_id)  # validates the id
        return self.root / "workorders" / wo_id / name

    # Global state ---------------------------------------------------------------------
    @property
    def _global_path(self) -> Path:
        return self.root / "factory.json"

    def load_global(self) -> dict[str, Any]:
        value = read_json(self._global_path, {}) or {}
        value.setdefault("own_comment_ids", [])
        value.setdefault("consumed_comment_ids", [])
        value.setdefault("cooldowns", {})
        value.setdefault("budget", {})
        value.setdefault("master_failures_seen", [])
        value.setdefault("triaged_issues", [])
        return value

    def save_global(self, value: dict[str, Any]) -> None:
        atomic_write_json(self._global_path, value)

    # Control flags ----------------------------------------------------------------------
    def flag(self, name: str) -> Path:
        if name not in ("STOP", "PAUSE"):
            raise ValueError(name)
        return self.root / name
