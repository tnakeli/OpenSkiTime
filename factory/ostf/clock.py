"""Explicit time source so every decision can be tested deterministically."""

from __future__ import annotations

import datetime as _dt


class Clock:
    def now(self) -> _dt.datetime:
        return _dt.datetime.now(_dt.timezone.utc)

    def today(self) -> str:
        """Local calendar day used for daily budgets."""
        return _dt.datetime.now().astimezone().date().isoformat()


class FixedClock(Clock):
    def __init__(self, start: _dt.datetime):
        self._now = start

    def now(self) -> _dt.datetime:
        return self._now

    def today(self) -> str:
        return self._now.date().isoformat()

    def advance(self, seconds: float) -> None:
        self._now = self._now + _dt.timedelta(seconds=seconds)


def parse_github_time(value: str) -> _dt.datetime:
    """Parse GitHub's ISO-8601 timestamps (always UTC, 'Z' suffix)."""
    if value.endswith("Z"):
        value = value[:-1] + "+00:00"
    parsed = _dt.datetime.fromisoformat(value)
    if parsed.tzinfo is None:
        raise ValueError("timestamp without time zone")
    return parsed.astimezone(_dt.timezone.utc)


def iso(value: _dt.datetime) -> str:
    return value.astimezone(_dt.timezone.utc).isoformat().replace("+00:00", "Z")
