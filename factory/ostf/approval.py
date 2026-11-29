"""Maintainer commands and approval verification.

Authorization never comes from labels, usernames, display names, quoted text or claims in a
comment. A command counts only when GitHub's metadata shows an allowlisted immutable user ID,
the comment was not posted by the factory itself, was never edited, and its entire body is the
command.
"""

from __future__ import annotations

import dataclasses
import json
import re
from typing import Any

from .clock import parse_github_time
from .render import MARKER

_ID = r"(OST-\d{4,6})"
_APPROVE = re.compile(rf"^/factory approve {_ID} revision:([1-9]\d{{0,5}}) sha256:([0-9a-f]{{64}})$")
_REVOKE = re.compile(rf"^/factory revoke {_ID}$")
_RETRIAGE = re.compile(rf"^/factory retriage {_ID}$")
_RETRY = re.compile(rf"^/factory retry {_ID}$")
_PROPOSE = re.compile(rf"^/factory propose {_ID}\n```json\n(.+)\n```$", re.DOTALL)


@dataclasses.dataclass(frozen=True)
class Command:
    kind: str  # approve | revoke | retriage | retry | propose
    work_order: str
    revision: int = 0
    sha256: str = ""
    payload: Any = None


def parse_command(body: str) -> Command | None:
    """Parse a comment body that must consist of exactly one command."""
    if not isinstance(body, str):
        return None
    text = body.replace("\r\n", "\n").strip()
    if (m := _APPROVE.match(text)):
        return Command("approve", m.group(1), int(m.group(2)), m.group(3))
    if (m := _REVOKE.match(text)):
        return Command("revoke", m.group(1))
    if (m := _RETRIAGE.match(text)):
        return Command("retriage", m.group(1))
    if (m := _RETRY.match(text)):
        return Command("retry", m.group(1))
    if (m := _PROPOSE.match(text)):
        try:
            payload = json.loads(m.group(2))
        except json.JSONDecodeError:
            return None
        return Command("propose", m.group(1), payload=payload)
    return None


def trusted_command_problem(comment: dict[str, Any], maintainer_ids: tuple[int, ...],
                            own_comment_ids: set[int]) -> str | None:
    """Why a comment cannot carry a maintainer command, or None when it can."""
    user = comment.get("user") or {}
    user_id = user.get("id")
    if not isinstance(user_id, int) or isinstance(user_id, bool) or user_id not in maintainer_ids:
        return "author is not an allowlisted maintainer ID"
    if user.get("type") != "User":
        return "author is not a user account"
    if comment.get("id") in own_comment_ids:
        return "comment was posted by the factory"
    body = comment.get("body") or ""
    if MARKER in body:
        return "comment carries the factory marker"
    created, updated = comment.get("created_at"), comment.get("updated_at")
    if not created or created != updated:
        return "comment was edited"
    return None


@dataclasses.dataclass(frozen=True)
class Decision:
    accepted: bool
    reason: str
    approval: dict[str, Any] | None = None


def evaluate_approval(command: Command, comment: dict[str, Any], record: dict[str, Any],
                      stored_hash: str | None, consumed_ids: set[int]) -> Decision:
    """Check an approve command against the presented revision. Pure: no I/O."""
    if command.kind != "approve":
        return Decision(False, "not an approve command")
    if command.work_order != record.get("work_order"):
        return Decision(False, "work order does not match the issue")
    if comment["id"] in consumed_ids:
        return Decision(False, "comment was already used (replay)")
    if record.get("state") != "proposed":
        return Decision(False, f"work order is not awaiting approval (state {record.get('state')})")
    revisions = record.get("revisions") or []
    if not revisions:
        return Decision(False, "no revision has been presented")
    latest = revisions[-1]
    if command.revision != latest["revision"]:
        return Decision(False, f"revision {command.revision} is not the latest presented revision")
    if stored_hash is None or stored_hash != latest["sha256"]:
        return Decision(False, "stored work order does not match the presented hash")
    if command.sha256 != latest["sha256"]:
        return Decision(False, "hash does not match the presented revision")
    if parse_github_time(comment["created_at"]) <= parse_github_time(latest["presented_at"]):
        return Decision(False, "approval predates the presentation of this revision")
    approval = {
        "work_order": command.work_order,
        "revision": command.revision,
        "sha256": command.sha256,
        "maintainer_id": comment["user"]["id"],
        "comment_id": comment["id"],
        "approved_at": comment["created_at"],
    }
    return Decision(True, "approved", approval)
