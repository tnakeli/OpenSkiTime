"""Secret and personal-data detection shared by redaction, output validation and logs."""

from __future__ import annotations

import base64
import re
from typing import Iterable

# Common credential formats. Deliberately broad: a false positive blocks publication and asks
# the maintainer, a false negative publishes a secret.
SECRET_PATTERNS: tuple[tuple[str, re.Pattern[str]], ...] = (
    ("github-token", re.compile(r"\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,})")),
    ("anthropic-key", re.compile(r"\bsk-ant-[A-Za-z0-9_\-]{20,}")),
    ("openai-key", re.compile(r"\bsk-(?:proj-|svcacct-|admin-)?[A-Za-z0-9_\-]{32,}")),
    ("google-api-key", re.compile(r"\bAIza[0-9A-Za-z_\-]{35}")),
    ("google-oauth-token", re.compile(r"\bya29\.[0-9A-Za-z_\-]{20,}")),
    ("google-refresh-token", re.compile(r"\b1//[0-9A-Za-z_\-]{30,}")),
    ("aws-access-key", re.compile(r"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")),
    ("slack-token", re.compile(r"\bxox[abprs]-[0-9A-Za-z-]{10,}")),
    ("jwt", re.compile(r"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}")),
    ("private-key", re.compile(r"-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY-----")),
    ("azure-connection", re.compile(r"AccountKey=[A-Za-z0-9+/=]{40,}")),
    (
        "assigned-secret",
        re.compile(
            r"(?i)\b(?:password|passwd|secret|api[_-]?key|access[_-]?token|client[_-]?secret)"
            r"\s*[:=]\s*[\"'][^\"'\s]{12,}[\"']"
        ),
    ),
)

EMAIL_RE = re.compile(r"\b[A-Za-z0-9._%+\-]+@([A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+)\b")


def encoded_variants(secret: str) -> set[str]:
    """Plain and simply encoded forms of a known secret value."""
    raw = secret.encode("utf-8")
    variants = {
        secret,
        secret[::-1],
        raw.hex(),
        raw.hex().upper(),
        base64.b64encode(raw).decode().rstrip("="),
        base64.urlsafe_b64encode(raw).decode().rstrip("="),
    }
    return {v for v in variants if len(v) >= 8}


class SecretMatcher:
    def __init__(self, known_secrets: Iterable[str] = ()):
        self._known: list[str] = []
        for secret in known_secrets:
            if secret and len(secret) >= 8:
                self._known.extend(sorted(encoded_variants(secret), key=len, reverse=True))

    def add(self, secret: str) -> None:
        if secret and len(secret) >= 8:
            self._known.extend(sorted(encoded_variants(secret), key=len, reverse=True))

    def find(self, text: str) -> list[str]:
        """Names of the secret kinds found in text (never the values)."""
        found = []
        for known in self._known:
            if known in text:
                found.append("known-credential")
                break
        for name, pattern in SECRET_PATTERNS:
            if pattern.search(text):
                found.append(name)
        return found

    def redact(self, text: str) -> str:
        for known in self._known:
            text = text.replace(known, "[REDACTED]")
        for _name, pattern in SECRET_PATTERNS:
            text = pattern.sub("[REDACTED]", text)
        return text


def foreign_emails(text: str, allowed_domains: Iterable[str]) -> list[str]:
    allowed = tuple(d.lower() for d in allowed_domains)
    result = []
    for match in EMAIL_RE.finditer(text):
        domain = match.group(1).lower()
        if not any(domain == a or domain.endswith("." + a) for a in allowed):
            result.append(domain)
    return result


def redact_emails(text: str) -> str:
    return EMAIL_RE.sub("[email]", text)
