"""Safe rendering of everything the factory publishes on GitHub.

Agent-produced and externally supplied text is always placed inside a code fence that it
cannot close, after control characters are removed and the length is capped. Text inside a
fence does not render links, images or mentions.
"""

from __future__ import annotations

import re
import unicodedata

MARKER = "<!-- openskitime-factory -->"
MAX_COMMENT_CHARS = 60_000

_CONTROL = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f​-‏‪-‮⁦-⁩]")
_COMMAND_LINE = re.compile(r"(?im)^(\s*)/factory")


def clean(text: str, limit: int) -> str:
    text = unicodedata.normalize("NFC", str(text)).replace("\r\n", "\n").replace("\r", "\n")
    text = _CONTROL.sub("", text)
    if len(text) > limit:
        text = text[:limit] + "\n[truncated]"
    return text


def neutralize_commands(text: str) -> str:
    """Agent text can never look like a factory command, even when quoted elsewhere."""
    return _COMMAND_LINE.sub(lambda m: f"{m.group(1)}[factory]", text)


def fence(text: str, limit: int = 20_000, info: str = "text") -> str:
    body = neutralize_commands(clean(text, limit))
    longest = max((len(m) for m in re.findall(r"`+", body)), default=0)
    ticks = "`" * max(3, longest + 1)
    return f"{ticks}{info}\n{body}\n{ticks}"


def plain(text: str, limit: int = 300) -> str:
    """Single-line trusted-context text (for example a title derived from agent output)."""
    text = clean(text, limit).replace("\n", " ")
    text = re.sub(r"(?i)/factory", "[factory]", text)
    # Neutralize Markdown and mentions in inline text.
    text = re.sub(r"([\\`*_{}\[\]()#+!|<>~])", r"\\\1", text)
    return text.replace("@", "@⁠")


def bullets(items, limit: int = 600) -> str:
    """A Markdown list of untrusted or agent-written items, each escaped by plain()."""
    return "\n".join(f"- {plain(item, limit)}" for item in items)


def details(summary: str, body: str) -> str:
    """A collapsed section; summary is trusted factory text, body is already rendered."""
    return f"<details><summary>{summary}</summary>\n\n{body}\n\n</details>"


def work_order_markdown(wo: dict) -> str:
    """Every field of a validated work order as readable Markdown (the hash covers the JSON)."""
    flags = " · ".join(f"{label}: {'yes' if wo.get(key) else 'no'}" for key, label in (
        ("allow_dependency_changes", "dependency changes"), ("allow_build_changes", "build changes"),
        ("desktop_e2e", "real-window E2E")))
    parts = [
        f"**{plain(wo['title'], 200)}**",
        plain(wo["objective"], 2000),
        "**Scope**\n" + bullets(wo["scope"]),
        "**Acceptance criteria**\n" + bullets(wo["acceptance_criteria"]),
        "**May change:** " + ", ".join(f"`{p}`" for p in wo["allowed_paths"]),
    ]
    if wo.get("constraints"):
        parts.append("**Constraints**\n" + bullets(wo["constraints"]))
    if wo.get("human_verification"):
        parts.append("**Manual checks**\n" + bullets(wo["human_verification"]))
    binary = wo.get("allow_binary_extensions") or []
    if binary:
        flags += " · binary files: " + ", ".join(plain(b, 10) for b in binary)
    parts.append(f"**Risk:** {plain(wo['risk_level'], 20)} · {flags}")
    return "\n\n".join(parts)


def comment(*parts: str) -> str:
    body = MARKER + "\n" + "\n\n".join(p for p in parts if p)
    if len(body) > MAX_COMMENT_CHARS:
        body = body[: MAX_COMMENT_CHARS - 20] + "\n\n[truncated]"
    return body
