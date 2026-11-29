"""Factory secrets protected with Windows DPAPI (user scope), standard library only.

Secrets never appear in command lines or logs. They reach the VM over PowerShell Direct
(VMBus) on stdin of the trusted host script.
"""

from __future__ import annotations

import ctypes
import os
import re
from pathlib import Path

_NAME = re.compile(r"^[a-z][a-z0-9_.-]{0,63}$")


class SecretError(RuntimeError):
    pass


def secret_strings(value: bytes | str) -> list[str]:
    """The whole value plus every long string inside it when it is JSON (OAuth documents hold
    several independent tokens that must each be recognized on their own)."""
    import json

    text = value.decode("utf-8", "replace") if isinstance(value, bytes) else value
    values = [text.strip()]
    try:
        parsed = json.loads(text)
    except ValueError:
        parsed = None
    stack = [parsed]
    while stack:
        item = stack.pop()
        if isinstance(item, dict):
            stack.extend(item.values())
        elif isinstance(item, list):
            stack.extend(item)
        elif isinstance(item, str) and token_like(item):
            values.append(item)
    return [v for v in values if len(v) >= 8]


def token_like(value: str) -> bool:
    """Long, high-entropy, whitespace-free strings: what OAuth tokens and keys look like, and
    what ordinary identifiers in the codebase do not."""
    import math
    from collections import Counter

    if len(value) < 20 or any(c.isspace() for c in value):
        return False
    # Tokens mix digits and letters; dotted names such as OpenSkiTime.Domain.Tests do not.
    if not (any(c.isdigit() for c in value) and any(c.isalpha() for c in value)):
        return False
    counts = Counter(value)
    entropy = -sum(n / len(value) * math.log2(n / len(value)) for n in counts.values())
    return entropy >= 3.5


class _Blob(ctypes.Structure):
    _fields_ = [("cbData", ctypes.c_uint32), ("pbData", ctypes.POINTER(ctypes.c_char))]


def _dpapi(data: bytes, protect: bool) -> bytes:
    if os.name != "nt":
        raise SecretError("DPAPI secret storage requires Windows")
    crypt32 = ctypes.windll.crypt32  # type: ignore[attr-defined]
    kernel32 = ctypes.windll.kernel32  # type: ignore[attr-defined]
    buffer = ctypes.create_string_buffer(data, len(data))
    blob_in = _Blob(len(data), ctypes.cast(buffer, ctypes.POINTER(ctypes.c_char)))
    blob_out = _Blob()
    entropy_bytes = b"openskitime-factory"
    entropy_buffer = ctypes.create_string_buffer(entropy_bytes, len(entropy_bytes))
    entropy = _Blob(len(entropy_bytes), ctypes.cast(entropy_buffer, ctypes.POINTER(ctypes.c_char)))
    flags = 0x1  # CRYPTPROTECT_UI_FORBIDDEN
    if protect:
        ok = crypt32.CryptProtectData(ctypes.byref(blob_in), None, ctypes.byref(entropy), None,
                                      None, flags, ctypes.byref(blob_out))
    else:
        ok = crypt32.CryptUnprotectData(ctypes.byref(blob_in), None, ctypes.byref(entropy), None,
                                        None, flags, ctypes.byref(blob_out))
    if not ok:
        raise SecretError("DPAPI operation failed")
    try:
        return ctypes.string_at(blob_out.pbData, blob_out.cbData)
    finally:
        kernel32.LocalFree(blob_out.pbData)


class SecretStore:
    def __init__(self, directory: Path, protect=None, unprotect=None):
        self.directory = directory
        self._protect = protect or (lambda d: _dpapi(d, True))
        self._unprotect = unprotect or (lambda d: _dpapi(d, False))

    def _path(self, name: str) -> Path:
        if not _NAME.match(name):
            raise SecretError(f"invalid secret name {name!r}")
        return self.directory / f"{name}.dpapi"

    def set(self, name: str, value: bytes) -> None:
        from .state import atomic_write_bytes

        atomic_write_bytes(self._path(name), self._protect(value))

    def get(self, name: str) -> bytes | None:
        path = self._path(name)
        if not path.exists():
            return None
        return self._unprotect(path.read_bytes())

    def get_text(self, name: str) -> str | None:
        value = self.get(name)
        return None if value is None else value.decode("utf-8")

    def names(self) -> list[str]:
        if not self.directory.is_dir():
            return []
        return sorted(p.stem for p in self.directory.glob("*.dpapi"))

    def all_values(self) -> list[str]:
        """Every stored secret and the tokens inside JSON credentials (for scanning)."""
        values: list[str] = []
        for name in self.names():
            try:
                values.extend(secret_strings(self.get(name) or b""))
            except SecretError:
                continue
        return values
