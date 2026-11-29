"""Append-only structured audit log (JSON lines) with redaction."""

from __future__ import annotations

import json
import os
import threading
from pathlib import Path
from typing import Any

from .clock import Clock, iso
from .redact import SecretMatcher, redact_emails


class Audit:
    def __init__(self, path: Path, clock: Clock, matcher: SecretMatcher | None = None,
                 echo: bool = False):
        self.path = path
        self.clock = clock
        self.matcher = matcher or SecretMatcher()
        self.echo = echo
        self._lock = threading.Lock()
        path.parent.mkdir(parents=True, exist_ok=True)

    def _clean(self, value: Any) -> Any:
        if isinstance(value, str):
            return redact_emails(self.matcher.redact(value))[:4000]
        if isinstance(value, dict):
            return {str(k): self._clean(v) for k, v in value.items()}
        if isinstance(value, (list, tuple)):
            return [self._clean(v) for v in value][:200]
        if value is None or isinstance(value, (int, float, bool)):
            return value
        return self._clean(str(value))

    def event(self, kind: str, /, **fields: Any) -> dict[str, Any]:
        entry = {"ts": iso(self.clock.now()), "event": kind}
        entry.update(self._clean(fields))
        line = json.dumps(entry, ensure_ascii=False, sort_keys=True)
        with self._lock:
            with open(self.path, "a", encoding="utf-8") as handle:
                handle.write(line + "\n")
                handle.flush()
                os.fsync(handle.fileno())
        if self.echo:
            print(line, flush=True)
        return entry

    def tail(self, limit: int = 50, work_order: str | None = None) -> list[dict[str, Any]]:
        try:
            with open(self.path, encoding="utf-8") as handle:
                lines = handle.readlines()
        except FileNotFoundError:
            return []
        entries = []
        for line in lines:
            try:
                entry = json.loads(line)
            except json.JSONDecodeError:
                continue
            if work_order and entry.get("work_order") != work_order:
                continue
            entries.append(entry)
        return entries[-limit:]
