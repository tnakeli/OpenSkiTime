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


def comment(*parts: str) -> str:
    body = MARKER + "\n" + "\n\n".join(p for p in parts if p)
    if len(body) > MAX_COMMENT_CHARS:
        body = body[: MAX_COMMENT_CHARS - 20] + "\n\n[truncated]"
    return body
