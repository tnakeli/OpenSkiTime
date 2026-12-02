"""The deterministic orchestrator: commands, scheduling, budgets, labels and the run wrapper.

Triage and the implementation pipeline live in triage.py and pipeline.py as mixins. All state
lives in the local Store; GitHub labels only mirror it.
"""

from __future__ import annotations

import datetime as dt
import json
import re
import threading
from typing import Any

from . import render
from .agents import adapter_for
from .approval import evaluate_approval, parse_command, trusted_command_problem
from .audit import Audit
from .backend import RunRequest, RunResult
from .clock import Clock, iso, parse_github_time
from .config import Config, FAMILIES
from .pipeline import PipelineMixin
from .proxy import EgressProxy
from .redact import SecretMatcher
from .secrets import SecretStore, secret_strings
from .state import Store
from .triage import TriageMixin
from .labels import FACTORY_LABELS, MANAGED_LABELS, STATE_LABELS
from .workorder import WorkOrderError, WorkOrderStore, path_problem

TERMINAL_STATES = ("blocked", "cancelled", "declined", "ready", "needs_info", "merged")
ACTIVE_STATES = ("approved", "developing", "verifying", "publishing", "reviewing", "checking",
                 "awaiting_ci")
COMMAND_STATES = ("triage", "proposed", "needs_info", "declined", "blocked", "cancelled",
                  "ready") + ACTIVE_STATES
PROPOSAL_LIMIT = 25_000
CO_AUTHORS = {
    "claude": "Claude (Anthropic) <noreply@anthropic.com>",
    "codex": "Codex (OpenAI) <noreply@openai.com>",
    "gemini": "Gemini (Google) <noreply@google.com>",
}


class Orchestrator(TriageMixin, PipelineMixin):
    MANAGED_LABELS = MANAGED_LABELS

    def __init__(self, config: Config, store: Store, github: Any, git: Any, backend: Any,
                 proxy: EgressProxy | None, audit: Audit, clock: Clock,
                 secrets: SecretStore | None = None, matcher: SecretMatcher | None = None,
                 dry_run: bool = False):
        self.cfg = config
        self.store = store
        self.wos = WorkOrderStore(store.root)
        self.gh = github
        self.git = git
        self.backend = backend
        self.proxy = proxy
        self.audit = audit
        self.clock = clock
        self.secrets = secrets
        self.matcher = matcher or SecretMatcher()
        self.dry_run = dry_run
        self._last_master_check: dt.datetime | None = None
        self._backend_status: tuple[bool, str] = (False, "not checked")
        self._last_step_failed = False
        # Parallel VMs. Orchestrator logic stays serial under one lock; a worker thread releases
        # it only while its VM job runs (see execute), so state, git and GitHub writes never
        # interleave. Records with a running worker are skipped by everything else.
        self.parallel = getattr(backend, "slots", 1) > 1
        self.lock = threading.Lock()
        self.wake = threading.Event()
        self._local = threading.local()
        self._busy: set[str] = set()
        self._in_use: set[int] = set()
        self._running_families: dict[str, int] = {}
        self._running_roles: dict[str, int] = {}
        self._workers: list[threading.Thread] = []

    # ---------------------------------------------------------------------------------
    # Tick
    # ---------------------------------------------------------------------------------
    def tick(self) -> str:
        if not self.parallel:
            return self._tick()
        with self.lock:
            return self._tick()

    def _tick(self) -> str:
        if self.store.flag("STOP").exists():
            return "stopped"
        if self.store.flag("PAUSE").exists():
            return "paused"
        limited = getattr(self.gh, "rate_limited_until", None)
        if callable(limited) and limited():
            # Every GitHub step would fail until the limit resets; running VM jobs continue.
            return "rate limited"
        unchecked: set[str] = self._busy_wos()
        commented, cursor = self._commented_issues()
        pending: set[int] = set()  # commented issues whose comments still have to be read
        for record in self.store.records():
            issue = int(record["issue"])
            # A record whose comments were never read (new) is always due: commands may predate it.
            due = commented is None or issue in commented or not record.get("comments_read")
            if record["work_order"] in unchecked:
                if due:
                    pending.add(issue)  # a busy record's comments are read on a later tick
                continue
            if record["state"] in COMMAND_STATES:
                if not due:
                    continue  # no comment on its issue since the last read
                self._guard(record, self.process_commands, record)
                if self._last_step_failed:
                    # A revoke may be waiting unseen: fail closed for this record until the
                    # commands have been read successfully.
                    unchecked.add(record["work_order"])
                    pending.add(issue)
        if commented is not None or not pending:
            self._save_comment_cursor(cursor, pending)
        self._unread_comment_issues = pending
        self._guard(None, self.check_master)
        for record in self.store.records():
            if record["work_order"] in unchecked:
                continue
            if record["state"] == "awaiting_ci":
                self._guard(record, self.check_ci, record)
            elif record["state"] == "publishing":
                self._guard(record, self.publish, record)
            elif record["state"] == "ready":
                self._guard(record, self.sync_ready, record)
        self._backend_status = self.backend.available()
        if not self._backend_status[0]:
            return f"execution disabled: {self._backend_status[1]}"
        if not self.parallel:
            # A failed preparation (for example a git outage) falls through to normal work and
            # is tried again on the next tick.
            if self.golden_refresh_due() and self._guard(None, self.refresh_golden, 0):
                return "golden refresh"
            for state, step in (("checking", self.check), ("verifying", self.verify),
                                ("reviewing", self.review), ("developing", self.develop),
                                ("approved", self.start)):
                for record in self.store.records():
                    if record["work_order"] in unchecked:
                        continue
                    if record["state"] == state and self._guard(record, step, record):
                        return f"{record['work_order']}: {step.__name__}"
            if self._guard(None, self.triage_next, unchecked):
                return "triage"
            return "idle"
        return self._dispatch_all(unchecked)

    # ---------------------------------------------------------------------------------
    # Parallel VMs
    # ---------------------------------------------------------------------------------
    def _free_slots(self) -> list[int]:
        ready = getattr(self.backend, "ready_slots", None)
        slots = ready if ready is not None else range(getattr(self.backend, "slots", 1))
        return [s for s in slots if s not in self._in_use]

    def _dispatch_all(self, unchecked: set[str]) -> str:
        """Start steps in priority order while VM slots are free. A step runs in its worker
        thread under the lock until its VM job starts; then the next one is considered."""
        started: list[str] = []
        acted = False
        if self.golden_refresh_due():
            for slot in self._free_slots():
                if self._refresh_wanted(slot):
                    outcome = self._dispatch(None, self.refresh_golden, slot, slot=slot)
                    if outcome == "running":
                        started.append(f"golden refresh {slot}")
                    elif outcome:
                        acted = True
            if started:
                return "; ".join(started)
            if any(self._refresh_wanted(s) for s in self._usable_slots()):
                # Wait for the running jobs to end, then refresh before new work. A failed
                # preparation is retried at the next poll.
                return "busy"
        for record in self.store.records():
            # A published change is verified and reviewed at the same time, in two VMs.
            if not self._free_slots():
                break
            wo = record["work_order"]
            if record["state"] != "checking" or wo in self._busy:
                continue
            # The other half may run already; a revoke or other command waiting unread on the
            # issue holds back the start of anything new.
            if wo in unchecked and not any(k.startswith(f"{wo}@") for k in self._busy):
                continue
            if int(record["issue"]) in getattr(self, "_unread_comment_issues", set()):
                continue
            for part, step in (("verify", self.verify), ("review", self.review)):
                current = self.store.load_record(wo) or record
                if not self._free_slots() or current["state"] != "checking" or f"{wo}@{part}" in self._busy:
                    continue
                if part == "verify" and not self.verify_due(current):
                    continue
                outcome = self._dispatch(current, step, current, key=f"{wo}@{part}")
                if outcome == "running":
                    started.append(f"{wo}: {part}")
                elif outcome:
                    acted = True
        for state, step in (("verifying", self.verify), ("reviewing", self.review),
                            ("developing", self.develop), ("approved", self.start)):
            for record in self.store.records():
                if not self._free_slots():
                    break
                if record["work_order"] in unchecked or record["work_order"] in self._busy_wos():
                    continue
                current = self.store.load_record(record["work_order"]) or record
                if current["state"] != state:
                    continue
                outcome = self._dispatch(current, step, current)
                if outcome == "running":
                    started.append(f"{record['work_order']}: {step.__name__}")
                elif outcome:
                    acted = True
        while self._free_slots():
            outcome = self._dispatch(None, self.triage_next, unchecked | self._busy_wos())
            if outcome == "running":
                started.append("triage")
            else:
                acted = acted or bool(outcome)
                break
        if started:
            return "; ".join(started)
        if acted:
            return "progress"
        return "busy" if self._in_use else "idle"

    def _busy_wos(self) -> set[str]:
        """Work orders with a step running: a key is the work order, or `OST-n@part` for the
        parallel verify and review of one change."""
        return {key.split("@", 1)[0] for key in self._busy}

    def _dispatch(self, record: dict | None, step, *args, slot: int | None = None,
                  key: str | None = None):
        """Run `step` in a worker thread holding a VM slot. Returns 'running' when the step's VM
        job has started (the worker continues in the background), otherwise the step's result.
        Called with the lock held; the lock is held again on return."""
        slot = self._free_slots()[0] if slot is None else slot
        self._in_use.add(slot)
        wo = record["work_order"] if record else None
        key = key or wo
        if key:
            self._busy.add(key)
        handoff = threading.Event()
        outcome: dict[str, Any] = {}

        state_at_dispatch = record["state"] if record else None

        def worker() -> None:
            self._local.slot = slot
            self._local.handoff = handoff
            self._local.busy = {key} if key else set()
            self._local.busy_key = key
            self.lock.acquire()
            try:
                # Another worker of the same work order may have saved it since it was loaded:
                # use the stored record, and skip the step when its state has moved on.
                current, step_args = record, args
                if record is not None:
                    current = self.store.load_record(record["work_order"]) or record
                    step_args = tuple(current if a is record else a for a in args)
                if current is not None and current["state"] != state_at_dispatch:
                    outcome["result"] = False
                else:
                    outcome["result"] = self._guard(current, step, *step_args)
            finally:
                self._busy.difference_update(self._local.busy)
                self._in_use.discard(slot)
                self._local.handoff = None
                outcome["done"] = True
                handoff.set()
                self.lock.release()
                self.wake.set()

        thread = threading.Thread(target=worker, name=f"factory-{key or step.__name__}-{slot}",
                                  daemon=True)
        self._workers = [t for t in self._workers if t.is_alive()] + [thread]
        thread.start()
        self.lock.release()
        try:
            handoff.wait()
        finally:
            self.lock.acquire()
        return outcome["result"] if outcome.get("done") else "running"

    def wait_for_workers(self, timeout: float | None = None) -> None:
        for thread in list(self._workers):
            thread.join(timeout)

    def active_runs(self) -> int:
        return len(self._in_use)

    def family_free(self, family: str) -> bool:
        """False while a family whose login is a refreshable credential file runs elsewhere:
        two runs would refresh the same token and one of them would lose its login."""
        return not (self.cfg.family(family).credential_files
                    and self._running_families.get(family, 0) > 0)

    # ---------------------------------------------------------------------------------
    # Nightly golden refresh
    # ---------------------------------------------------------------------------------
    def _local_now(self) -> dt.datetime:
        return self.clock.now().astimezone()

    def _night(self) -> str:
        """The night a refresh belongs to: the local date at the start of its window."""
        hour = min(self.cfg.vm.refresh_hour, 23)
        return (self._local_now() - dt.timedelta(hours=hour)).date().isoformat()

    def golden_refresh_due(self) -> bool:
        hour = self.cfg.vm.refresh_hour
        if hour >= 24 or self.dry_run:
            return False
        # A four-hour window at night: a factory started during the day does not refresh then.
        if (self._local_now().hour - hour) % 24 >= 4:
            return False
        return any(self._refresh_wanted(s) for s in self._usable_slots())

    def _usable_slots(self) -> set[int]:
        """VMs that passed their host check or are running a job; an unavailable VM never holds
        up the others."""
        ready = getattr(self.backend, "ready_slots", None)
        if ready is None:
            ready = range(getattr(self.backend, "slots", 1))
        return set(ready) | self._in_use

    def _refresh_wanted(self, slot: int) -> bool:
        if self.cfg.vm.refresh_hour >= 24:
            return False
        golden = self.store.load_global().get("golden") or {}
        entry = golden.get(self._vm_name(slot)) or {}
        today = self._night()
        # One attempt per night; a failed refresh keeps the old checkpoint until the next night.
        return entry.get("day") != today

    def _vm_name(self, slot: int) -> str:
        pool = getattr(self.backend, "pool", None)
        return pool[slot][0] if pool else self.cfg.vm.name

    def refresh_golden(self, slot: int) -> bool:
        """Rebuild the VM's 'clean' checkpoint on the latest master (vm/guest/warm.ps1)."""
        name = self._vm_name(slot)
        self.git.fetch()
        head = self.git.rev(f"origin/{self.cfg.base_branch}")
        state = self.store.load_global()
        golden = state.setdefault("golden", {})
        previous = golden.get(name) or {}
        today = self._night()
        if previous.get("sha") == head and previous.get("status") == "ok":
            golden[name] = dict(previous, day=today)
            self.store.save_global(state)
            self.audit.event("golden_refresh_skipped", vm=name, sha=head, reason="master unchanged")
            return True
        golden[name] = dict(previous, day=today)  # counted as tonight's attempt before it runs
        self.store.save_global(state)
        bundle = self.cfg.staging_dir / "bundles" / f"golden-{slot}.bundle"
        self.git.bundle(self.cfg.base_branch, head, bundle)
        stamp = self.clock.now().strftime("%Y%m%dT%H%M%S")
        request = RunRequest(
            run_id=f"golden-{slot}-{stamp}", role="refresh", family=None, head_sha=head,
            base_sha=head, bundle=bundle, files={}, profile="restore",
            timeout=self.cfg.timeouts.verify, phases=(("restore", "restore"), ("build", "none")))
        result = self.execute(None, request)
        state = self.store.load_global()
        state.setdefault("golden", {})[name] = {
            "day": today, "sha": head if result.status == "ok" else previous.get("sha"),
            "status": result.status, "at": iso(self.clock.now())}
        self.store.save_global(state)
        self.audit.event("golden_refresh", vm=name, sha=head, status=result.status,
                         detail=result.detail[:300])
        return True

    def _guard(self, record: dict | None, func, *args) -> bool:
        """Run one step; a failure blocks only that record and never stops the loop."""
        self._last_step_failed = False
        try:
            result = bool(func(*args))
            if record is not None:
                current = self.store.load_record(record["work_order"])
                if current and current["state"] not in TERMINAL_STATES and (
                        current.get("errors") or {}).get(func.__name__):
                    current["errors"].pop(func.__name__)  # errors count only when consecutive
                    self.store.save_record(current)
            return result
        except Exception as error:  # noqa: BLE001 - every failure is recorded and recoverable
            self._last_step_failed = True
            self.audit.event("step_error", step=func.__name__, error=f"{type(error).__name__}: {error}",
                             work_order=(record or {}).get("work_order"), transient=_transient(error))
            if record is not None and not _transient(error):
                try:
                    current = self.store.load_record(record["work_order"]) or record
                    if current["state"] in TERMINAL_STATES:
                        return False  # already stopped; never re-block or re-post
                    count = current.setdefault("errors", {}).get(func.__name__, 0) + 1
                    current["errors"][func.__name__] = count
                    self.store.save_record(current)
                    if count >= max(2, self.cfg.max_attempts + 1):
                        self.block(current, f"{func.__name__} failed repeatedly: "
                                            f"{type(error).__name__}: {str(error)[:300]}")
                except Exception as nested:  # noqa: BLE001 - e.g. the issue itself is gone
                    self.audit.event("block_failed", work_order=record.get("work_order"),
                                     error=f"{type(nested).__name__}: {nested}")
            return False

    def recover(self) -> None:
        """Called once at startup: make sure no VM run survived an orchestrator crash (every VM
        of the pool is turned off and restored)."""
        # Reset first: a VM left running by a crash (for example in the middle of a golden
        # refresh) fails its host check until it is turned off and its checkpoint repaired.
        try:
            self.backend.reset()
        except Exception as error:  # noqa: BLE001 - reported; the host check below decides
            self.audit.event("recover_reset_failed", error=str(error))
        ok, reason = self.backend.available()
        self.audit.event("recover", backend=reason)

    # ---------------------------------------------------------------------------------
    # Records, labels and comments
    # ---------------------------------------------------------------------------------
    def new_record(self, issue: dict[str, Any], wo_id: str) -> dict[str, Any]:
        record = {
            "work_order": wo_id,
            "issue": int(issue["number"]),
            "issue_title": render.clean(issue.get("title") or "", 200),
            "state": "triage",
            "created_at": iso(self.clock.now()),
            "revisions": [],
            "approval": None,
            "comments_seen": 0,
            "attempts": {},
            "task": None,
            "history": [],
            "labels": {"issue": sorted({label.get("name") for label in issue.get("labels") or []}
                                       & MANAGED_LABELS), "pr": []},
        }
        self.store.save_record(record)
        self.audit.event("issue_discovered", work_order=wo_id, issue=record["issue"])
        return record

    def set_state(self, record: dict[str, Any], state: str, note: str = "") -> None:
        record["state"] = state
        record["updated_at"] = iso(self.clock.now())
        record.setdefault("history", []).append({"ts": record["updated_at"], "state": state,
                                                 "note": note[:500]})
        record["history"] = record["history"][-100:]
        self.store.save_record(record)
        self.audit.event("state", work_order=record["work_order"], state=state, note=note)
        self.sync_labels(record)

    def block(self, record: dict[str, Any], reason: str, details: list[str] | None = None) -> None:
        record["blocked_reason"] = reason[:1000]
        if record["state"] in ACTIVE_STATES or record["state"] == "proposed":
            record["blocked_from"] = record["state"]
        self.set_state(record, "blocked", reason)
        retry = (f"`/factory retry {record['work_order']}` to continue from where it stopped "
                 "(the approval stays valid), " if record.get("blocked_from") and record.get("approval")
                 else "")
        parts = [f"**Factory stopped work on {record['work_order']}.** {render.plain(reason, 600)}",
                 f"A maintainer decision is needed. Reply {retry}`/factory retriage "
                 f"{record['work_order']}` to start over, or propose a new revision."]
        if details:
            parts.insert(1, render.fence("\n".join(details), 8000))
        self.post(record["issue"], *parts)

    def sync_labels(self, record: dict[str, Any]) -> None:
        desired = STATE_LABELS.get(record["state"], [])
        applied = record.setdefault("labels", {"issue": [], "pr": []})
        targets = [("issue", record["issue"])]
        task = record.get("task") or {}
        if task.get("pr_number"):
            targets.append(("pr", task["pr_number"]))
        for key, number in targets:
            current = set(applied.get(key) or [])
            want = set(desired)
            try:
                for label in sorted(current - want):
                    self.gh.remove_label(number, label)
                if want - current:
                    self.gh.add_labels(number, sorted(want - current))
                applied[key] = sorted(want)
            except Exception as error:  # noqa: BLE001 - labels are display only
                self.audit.event("label_error", work_order=record["work_order"], error=str(error))
        self.store.save_record(record)

    def safe_body(self, body: str) -> str:
        """Last check before anything reaches GitHub: known credentials and token formats are
        redacted, whatever path the text took."""
        found = self.matcher.find(body)
        if found:
            self.audit.event("secret_redacted", kinds=sorted(set(found)))
            body = self.matcher.redact(body)
        return body

    def leaks(self, raw: str, parsed: Any) -> list[str]:
        """Secret kinds in an agent's output, checked on the raw text and on every decoded string
        value (JSON escapes such as \\u0067hp_, \\" or \\\\ would otherwise hide a token)."""
        found = self.matcher.find(raw)
        for value in _strings(parsed):
            found += self.matcher.find(value)
        found += self.matcher.find("\n".join(_strings(parsed)))
        return sorted(set(found))

    def redact_value(self, value: Any) -> Any:
        if isinstance(value, str):
            return self.matcher.redact(value)
        if isinstance(value, list):
            return [self.redact_value(v) for v in value]
        if isinstance(value, dict):
            return {k: self.redact_value(v) for k, v in value.items()}
        return value

    def post(self, number: int, *parts: str) -> dict[str, Any] | None:
        body = self.safe_body(render.comment(*parts))
        comment = self.gh.create_comment(number, body)
        if comment and isinstance(comment.get("id"), int):
            state = self.store.load_global()
            state["own_comment_ids"] = (state["own_comment_ids"] + [comment["id"]])[-5000:]
            self.store.save_global(state)
        self.audit.event("github_comment", number=number, chars=len(body))
        return comment

    # ---------------------------------------------------------------------------------
    # Maintainer commands
    # ---------------------------------------------------------------------------------
    # The first cursor lies this far back on the host clock, far beyond any plausible skew to
    # GitHub; later cursors come from GitHub's own comment timestamps.
    INITIAL_COMMENT_LOOKBACK = dt.timedelta(days=1)

    def _commented_issues(self) -> tuple[set[int] | None, tuple[str, list[int]] | None]:
        """The issues with a comment since the last read, from one repository-wide request, and
        the cursor for the next read (the newest `updated_at` GitHub returned; re-reading that
        comment is harmless because each record keeps its own cursor). None reads every record's
        comments: no cursor yet, or the request failed or returned something unexpected."""
        state = self.store.load_global()
        cursor = state.get("repo_comments_since")
        lister = getattr(self.gh, "list_repo_comments", None)
        if not callable(lister):
            return None, None
        if not cursor:
            return None, (iso(self.clock.now() - self.INITIAL_COMMENT_LOOKBACK), [])
        try:
            comments = lister(cursor)
            issues = {int(n) for n in state.get("pending_comment_issues", [])}
            # Comments at the cursor's exact time that were already seen ("since" is inclusive).
            seen_at_cursor = {int(i) for i in state.get("repo_comments_ids_at_since", [])}
            newest, newest_ids = cursor, set(seen_at_cursor)
            for comment in comments:
                if str(comment["updated_at"]) == cursor and int(comment["id"]) in seen_at_cursor:
                    continue
                tail = str(comment["issue_url"]).rstrip("/").rsplit("/", 1)[-1]
                if not (tail.isascii() and tail.isdigit()):
                    raise ValueError(f"unexpected issue_url {comment['issue_url']!r}")
                issues.add(int(tail))
                updated = str(comment["updated_at"])
                # Compared as times (the first cursor and GitHub's timestamps differ in format);
                # a malformed time raises and never becomes the cursor.
                if parse_github_time(updated) > parse_github_time(newest):
                    newest, newest_ids = updated, set()
                if updated == newest:
                    newest_ids.add(int(comment["id"]))
        except Exception as error:  # noqa: BLE001 - falls back to reading every record
            self.audit.event("step_error", step="list_repo_comments",
                             error=f"{type(error).__name__}: {error}", transient=_transient(error))
            return None, None
        return issues, (newest, sorted(newest_ids))

    def _save_comment_cursor(self, cursor: tuple[str, list[int]] | None, pending: set[int]) -> None:
        if cursor is None:
            return
        state = self.store.load_global()
        state["repo_comments_since"], state["repo_comments_ids_at_since"] = cursor
        state["pending_comment_issues"] = sorted(pending)
        self.store.save_global(state)

    def _new_comments(self, record: dict[str, Any]) -> list[dict[str, Any]]:
        comments = self.gh.list_issue_comments(record["issue"], since=record.get("comments_seen_at"))
        seen = int(record.get("comments_seen") or 0)
        return sorted((c for c in comments if int(c["id"]) > seen), key=lambda c: int(c["id"]))

    def _trusted_command(self, comment: dict[str, Any]):
        command = parse_command(comment.get("body") or "")
        if command is None:
            return None, None
        state = self.store.load_global()
        problem = trusted_command_problem(comment, self.cfg.maintainer_ids,
                                          set(state["own_comment_ids"]))
        return command, problem

    def process_commands(self, record: dict[str, Any]) -> bool:
        """Apply maintainer commands in comment order. The comment cursor is saved in the same
        record write as the command's effect, so a crash never skips a command."""
        acted = False
        for comment in self._new_comments(record):
            record = self.store.load_record(record["work_order"]) or record
            command, problem = self._trusted_command(comment)
            record["comments_seen"] = int(comment["id"])
            record["comments_seen_at"] = comment.get("created_at")
            if command is not None and problem:
                self.audit.event("command_rejected", work_order=record["work_order"],
                                 comment_id=comment["id"], kind=command.kind, reason=problem,
                                 author_id=(comment.get("user") or {}).get("id"))
            elif command is not None and command.work_order != record["work_order"]:
                self.audit.event("command_rejected", work_order=record["work_order"],
                                 comment_id=comment["id"], reason="names another work order")
            elif command is not None:
                handler = {"approve": self._cmd_approve, "revoke": self._cmd_revoke,
                           "retriage": self._cmd_retriage, "propose": self._cmd_propose,
                           "retry": self._cmd_retry}[command.kind]
                handler(record, command, comment)  # every handler saves the record
                acted = True
                continue
            self.store.save_record(record)
        if not acted:
            record = self.store.load_record(record["work_order"]) or record
            if not record.get("comments_read"):
                record["comments_read"] = True
                self.store.save_record(record)
        return acted

    def _consume(self, comment: dict[str, Any]) -> None:
        state = self.store.load_global()
        state["consumed_comment_ids"] = (state["consumed_comment_ids"] + [comment["id"]])[-5000:]
        self.store.save_global(state)

    def _cmd_approve(self, record, command, comment) -> None:
        consumed = set(self.store.load_global()["consumed_comment_ids"])
        stored_hash = None
        revisions = record.get("revisions") or []
        if revisions:
            try:
                self.wos.load(record["work_order"], revisions[-1]["revision"], revisions[-1]["sha256"])
                stored_hash = revisions[-1]["sha256"]
            except (WorkOrderError, OSError, ValueError) as error:
                self.audit.event("workorder_tampered", work_order=record["work_order"], error=str(error))
        decision = evaluate_approval(command, comment, record, stored_hash, consumed)
        if not decision.accepted:
            self.store.save_record(record)
            self._consume(comment)
            self.audit.event("approval_rejected", work_order=record["work_order"],
                             comment_id=comment["id"], reason=decision.reason)
            self.post(record["issue"], f"Approval not accepted: {render.plain(decision.reason)}.")
            return
        record["approval"] = decision.approval
        record["task"] = None
        record["attempts"] = {}
        record["errors"] = {}
        record.pop("revoked", None)  # a new approval supersedes an earlier revocation
        self.audit.event("approval_verified", **decision.approval)
        self.set_state(record, "approved", f"revision {command.revision} approved")
        self._consume(comment)
        self.post(record["issue"],
                  f"Approved {record['work_order']} revision {command.revision} "
                  f"(sha256 `{command.sha256}`) by maintainer ID {comment['user']['id']}. "
                  "The work order is now fixed: later comments and issue edits do not change it.")

    def _cmd_revoke(self, record, command, comment) -> None:
        if record["state"] == "cancelled":
            self.store.save_record(record)
            return
        previous = record["state"]
        record.pop("pending_triage", None)
        record["revoked"] = {"comment_id": comment["id"], "at": comment["created_at"]}
        self.audit.event("approval_revoked", work_order=record["work_order"],
                         comment_id=comment["id"], previous_state=previous)
        self.set_state(record, "cancelled", f"revoked by maintainer (was {previous})")
        self._consume(comment)
        self.post(record["issue"], f"Revoked {record['work_order']}. The factory will not "
                  "continue this work order. The branch and draft pull request are left as they are.")

    def _cmd_retriage(self, record, command, comment) -> None:
        if record["state"] in ACTIVE_STATES:
            self.store.save_record(record)
            self.post(record["issue"], f"{record['work_order']} is active. Revoke it before re-triage.")
            return
        record["approval"] = None
        record["task"] = None
        record["attempts"] = {}
        record["errors"] = {}
        record.pop("revoked", None)
        record.pop("pending_triage", None)
        record.pop("blocked_from", None)
        self.set_state(record, "triage", "re-triage requested by maintainer")

    def _cmd_retry(self, record, command, comment) -> None:
        """Continue a blocked task from the step that stopped, under its existing approval."""
        if record["state"] == "blocked" and _blocked_from_proposal(record) and not record.get("revoked"):
            # A proposal stopped by a failure (for example reading its comments): it waits for
            # the maintainer's decision again; any approval still needs the hash.
            record["errors"] = {}
            record.pop("blocked_reason", None)
            record.pop("blocked_from", None)
            self.audit.event("task_retried", work_order=record["work_order"], resume="proposed",
                             comment_id=comment["id"])
            self.set_state(record, "proposed", "retry requested by maintainer")
            self._consume(comment)
            self.post(record["issue"], f"{record['work_order']} is waiting for approval of its "
                      "latest proposed revision again.")
            return
        resume = record.get("blocked_from") or last_active_state(record)
        task = record.get("task") or {}
        if (record["state"] != "blocked" or resume not in ACTIVE_STATES or not record.get("approval")
                or record.get("revoked")):
            self.store.save_record(record)
            self.post(record["issue"], f"{record['work_order']} cannot be retried in state "
                      f"{render.plain(record['state'], 40)}. Use `/factory retriage "
                      f"{record['work_order']}` to start over.")
            return
        if resume in ("verifying", "publishing") and not task.get("pending_patch"):
            resume = "developing"
        if resume == "checking":
            verified = task.get("check_verify") or {}
            if not (verified.get("sha") == task.get("head_sha") and verified.get("passed")):
                task["check_verify"] = None  # verify the published change again
            # A passed verification stays: the reviews then conclude with one more round.
        if resume != "approved" and not task.get("branch"):
            resume = "approved"
        record["attempts"] = {}
        record["errors"] = {}
        if task:
            task["verify_failures"] = 0
            # A task stopped at the review iteration limit gets one more round; otherwise the
            # retry would conclude the same review and stop again at once.
            if task.get("iteration", 0) >= self.cfg.max_review_iterations:
                task["iteration"] = max(0, self.cfg.max_review_iterations - 1)
        record.pop("blocked_reason", None)
        record.pop("blocked_from", None)
        self.audit.event("task_retried", work_order=record["work_order"], resume=resume,
                         comment_id=comment["id"])
        self.set_state(record, resume, "retry requested by maintainer")
        self._consume(comment)
        self.post(record["issue"], f"Retrying {record['work_order']} from the {resume} step under "
                  "the existing approval.")

    def _cmd_propose(self, record, command, comment) -> None:
        if record["state"] in ACTIVE_STATES:
            self.store.save_record(record)
            self.post(record["issue"], f"{record['work_order']} is active. Revoke it before "
                      "proposing a new revision.")
            return
        payload = command.payload if isinstance(command.payload, dict) else {}
        payload = dict(payload)
        payload["work_order"] = record["work_order"]
        payload["source_issue"] = record["issue"]
        payload["revision"] = self.next_revision(record)
        try:
            self.present_work_order(record, payload, "maintainer proposal")
        except WorkOrderError as error:
            self.store.save_record(record)
            self.post(record["issue"], "The proposed revision was not accepted:",
                      render.fence("\n".join(error.problems), 4000))

    def next_revision(self, record: dict[str, Any]) -> int:
        """A fresh revision number: after every presented and every stored revision, so a
        revision file left by an interrupted presentation never blocks the next one."""
        presented = max((r["revision"] for r in record.get("revisions") or []), default=0)
        return max(presented, self.wos.latest_revision(record["work_order"])) + 1

    def revoke_requested(self, record: dict[str, Any]) -> bool:
        """Cancel check during a run: an unprocessed trusted revoke for this work order."""
        for comment in self._new_comments(record):
            command, problem = self._trusted_command(comment)
            if command and not problem and command.kind == "revoke" \
                    and command.work_order == record["work_order"]:
                return True
        return False

    # ---------------------------------------------------------------------------------
    # Work order presentation
    # ---------------------------------------------------------------------------------
    def present_work_order(self, record: dict[str, Any], proposal: dict[str, Any],
                           origin: str, assessment: str = "") -> None:
        from .workorder import SPECIFICATION_LIMIT, content_hash, render as render_wo, validate

        work_order = validate(proposal, self.cfg.policy)
        rendered = render_wo(work_order)
        if len(rendered) > PROPOSAL_LIMIT:
            raise WorkOrderError([f"the work order is {len(rendered)} characters; at most "
                                  f"{PROPOSAL_LIMIT} can be presented in full for approval"])
        if self.leaks(rendered, work_order):
            raise WorkOrderError(["the work order contains text that looks like a secret; it would "
                                  "be redacted and could not be shown exactly as hashed"])
        digest = content_hash(work_order)
        command = (f"/factory approve {work_order['work_order']} revision:{work_order['revision']} "
                   f"sha256:{digest}")
        # Readable Markdown of every field for the maintainer; the exact JSON that the hash covers
        # and the frozen specification stay available in collapsed sections.
        parts = [
            f"### Work order {work_order['work_order']} · revision {work_order['revision']}",
            assessment,
            render.work_order_markdown(work_order),
            render.details("Specification: the issue text, frozen with this revision",
                           render.fence(work_order["specification"], SPECIFICATION_LIMIT + 100))
            if work_order.get("specification") else "",
            render.details(f"Exact work order (JSON, SHA-256 <code>{digest}</code>)",
                           render.fence(rendered, PROPOSAL_LIMIT + 100, "json")),
            "To approve, post a new comment that contains only:\n\n"
            f"`{command}`\n\n"
            f"Origin: {origin}. Approval covers exactly this revision; later edits and comments "
            "do not change it.",
        ]
        if len(render.comment(*parts)) > render.MAX_COMMENT_CHARS - 500:
            raise WorkOrderError(["the work order does not fit in one comment; shorten it"])
        record.pop("pending_triage", None)
        self.wos.save(work_order)
        comment = self.post(record["issue"], *parts)
        created = (comment or {}).get("created_at") or iso(self.clock.now())
        record.setdefault("revisions", []).append({
            "revision": work_order["revision"], "sha256": digest,
            "presented_at": created, "comment_id": (comment or {}).get("id"),
        })
        record["approval"] = None
        self.audit.event("workorder_created", work_order=work_order["work_order"],
                         revision=work_order["revision"], sha256=digest, origin=origin)
        self.set_state(record, "proposed", f"revision {work_order['revision']} presented")

    def approved_work_order(self, record: dict[str, Any]) -> dict[str, Any]:
        approval = record.get("approval")
        if not approval:
            raise WorkOrderError(["no approval record"])
        if record.get("revoked"):
            raise WorkOrderError(["approval was revoked"])
        return self.wos.load(record["work_order"], approval["revision"], approval["sha256"])

    # ---------------------------------------------------------------------------------
    # Families, budgets and runs
    # ---------------------------------------------------------------------------------
    def family_ready(self, family: str, role: str, ignore_busy: bool = False) -> bool:
        """Enabled, out of cooldown, within budget and (unless ignore_busy) not running in
        another VM with a login that only one run may use at a time."""
        fam = self.cfg.family(family)
        if not fam.enabled or role not in fam.roles:
            return False
        state = self.store.load_global()
        until = state["cooldowns"].get(family)
        if until and parse_github_time(until) > self.clock.now():
            return False
        if not ignore_busy and not self.family_free(family):
            return False
        budget = state["budget"]
        today = budget.get("day") == self.clock.today()
        # Jobs running in other VMs are not charged yet; count them already.
        running = self._running_families.get(family, 0)
        total = (budget.get("total", 0) if today else 0) + sum(self._running_roles.values())
        if (budget.get("runs", {}).get(family, 0) if today else 0) + running >= fam.daily_runs:
            return False
        if today and budget.get("minutes", {}).get(family, 0) >= fam.daily_minutes:
            return False
        if total >= self.cfg.daily_runs_total:
            return False
        return True

    def pick_family(self, role: str, exclude: set[str] = frozenset(),
                    order: tuple[str, ...] = FAMILIES) -> str | None:
        for family in order:
            if family not in exclude and self.family_ready(family, role):
                return family
        return None

    def _charge(self, family: str | None, seconds: float) -> None:
        state = self.store.load_global()
        budget = state["budget"]
        if budget.get("day") != self.clock.today():
            budget.clear()
            budget.update({"day": self.clock.today(), "runs": {}, "minutes": {}, "total": 0})
        budget["total"] = budget.get("total", 0) + 1
        if family:
            budget["runs"][family] = budget["runs"].get(family, 0) + 1
            budget["minutes"][family] = budget["minutes"].get(family, 0) + int(seconds // 60) + 1
        self.store.save_global(state)

    def cooldown(self, family: str, reason: str) -> None:
        minutes = self.cfg.family(family).cooldown_minutes
        state = self.store.load_global()
        until = self.clock.now() + dt.timedelta(minutes=minutes)
        state["cooldowns"][family] = iso(until)
        self.store.save_global(state)
        self.audit.event("provider_cooldown", family=family, until=iso(until), reason=reason)

    def set_profile(self, name: str, client: str | None = None) -> None:
        """Proxy profile of one VM address (parallel VMs), or of the single VM."""
        if self.proxy is None:
            return
        fields = {"client": client} if client else {}
        if name == "none":
            self.proxy.set_profile("none", (), **fields)
            return
        profiles = self.cfg.proxy_profiles()
        if name not in profiles:
            raise ValueError(f"unknown proxy profile {name}")
        self.proxy.set_profile(name, profiles[name], **fields)

    def _stop_now(self) -> bool:
        flag = self.store.flag("STOP")
        try:
            return flag.exists() and flag.read_text().strip() == "now"
        except OSError:
            return False

    def run_id(self, record: dict[str, Any], step: str) -> str:
        stamp = self.clock.now().strftime("%Y%m%dT%H%M%S")
        count = record.setdefault("run_counter", 0) + 1
        record["run_counter"] = count
        self.store.save_record(record)
        return f"{record['work_order'].lower()}-{step}-{count}-{stamp}"

    def credentials_for(self, family: str) -> tuple[dict[str, str], dict[str, bytes]]:
        fam = self.cfg.family(family)
        env: dict[str, str] = {}
        files: dict[str, bytes] = {}
        if self.secrets is None:
            return env, files
        if fam.token_secret and fam.token_env:
            token = self.secrets.get_text(fam.token_secret)
            if token:
                env[fam.token_env] = token.strip()
        for index, relative in enumerate(fam.credential_files):
            check = relative[len("profile:"):] if relative.startswith("profile:") else relative
            if path_problem(check):
                raise ValueError(f"invalid credential path for {family}: {relative}")
            value = self.secrets.get(f"{family}-cred-{index}")
            if value is not None:
                files[relative] = value
        return env, files

    def store_credentials(self, family: str, returned: dict[str, bytes]) -> None:
        if self.secrets is None:
            return
        fam = self.cfg.family(family)
        for index, relative in enumerate(fam.credential_files):
            value = returned.get(relative)
            if value is None:
                continue
            old = self.secrets.get(f"{family}-cred-{index}")
            if old is not None and not _same_json_shape(old, value):
                self.audit.event("credential_rejected", family=family, file=relative)
                continue
            self.secrets.set(f"{family}-cred-{index}", value)
            for secret in secret_strings(value):
                self.matcher.add(secret)

    def execute(self, record: dict[str, Any] | None, request: RunRequest) -> RunResult:
        """Run one VM job with cancellation, budgets, cooldowns and audit."""
        last_check = [self.clock.now()]

        def cancel() -> bool:
            if self._stop_now():
                return True
            if record is None:
                return False
            now = self.clock.now()
            if (now - last_check[0]).total_seconds() < 60:
                return False
            last_check[0] = now
            try:
                return self.revoke_requested(record)
            except Exception:  # noqa: BLE001 - a GitHub outage must not stop the run
                return False

        slot = getattr(self._local, "slot", None)
        handoff = getattr(self._local, "handoff", None)
        client = self.backend.address(slot) if self.parallel and slot is not None else None
        fields = {"vm": self._vm_name(slot)} if self.parallel and slot is not None else {}
        self.audit.event("run_start", run_id=request.run_id, role=request.role,
                         family=request.family, work_order=(record or {}).get("work_order"),
                         profile=request.profile, timeout=request.timeout, **fields)

        def set_profile(name: str) -> None:
            self.set_profile(name, client)

        if handoff is None:
            try:
                result = self.backend.run(request, cancel, set_profile)
            finally:
                set_profile("none")
        else:
            # A worker thread: the VM job runs without the lock, so other steps can start.
            if record is not None:
                key = getattr(self._local, "busy_key", None) or record["work_order"]
                self._busy.add(key)
                self._local.busy.add(key)
            # Running jobs count against the daily budgets until they are charged.
            if request.family:
                self._running_families[request.family] = self._running_families.get(request.family, 0) + 1
            self._running_roles[request.role] = self._running_roles.get(request.role, 0) + 1

            def locked_cancel() -> bool:
                with self.lock:
                    return cancel()

            self.lock.release()
            handoff.set()
            try:
                result = self.backend.run(request, locked_cancel, set_profile, slot=slot)
            finally:
                # The lock is taken back whatever happens, so the worker always owns it again.
                try:
                    set_profile("none")
                finally:
                    self.lock.acquire()
                    if request.family:
                        self._running_families[request.family] -= 1
                    self._running_roles[request.role] -= 1
        if request.family:
            self._charge(request.family, result.seconds)
            log = (result.outputs.get("log.txt", b"") + result.outputs.get("agent-output.txt", b""))
            if result.status != "ok" and adapter_for(self.cfg.family(request.family)).usage_limited(
                    log.decode("utf-8", "replace") + result.detail):
                result.status = "usage_limit"
            if result.status == "usage_limit":
                self.cooldown(request.family, "usage limit reported")
            if result.credential_files:
                self.store_credentials(request.family, result.credential_files)
        tail = ""
        if result.status != "ok":
            # The tail of the guest log tells why a run failed; the audit log redacts secrets.
            tail = result.outputs.get("log.txt", b"").decode("utf-8", "replace")[-1500:]
        self.audit.event("run_end", run_id=request.run_id, status=result.status,
                         exit_code=result.exit_code, seconds=round(result.seconds),
                         detail=result.detail[:500], log_tail=tail,
                         work_order=(record or {}).get("work_order"))
        return result

    MAX_INFRA_ERRORS = 4

    def refund_if_not_agent_fault(self, record: dict[str, Any], step: str, status: str) -> bool:
        """A usage limit, a cancellation or a VM problem is not the agent's failure: give the
        attempt back. Repeated VM problems in a row still block the task, with the real reason."""
        infra = record.setdefault("infra_errors", {})
        if status in ("usage_limit", "cancelled", "infra_error"):
            record["attempts"][step] = max(0, record["attempts"].get(step, 1) - 1)
            if status == "infra_error":
                infra[step] = infra.get(step, 0) + 1
            self.store.save_record(record)
            if infra.get(step, 0) >= self.MAX_INFRA_ERRORS and record["state"] not in TERMINAL_STATES:
                self.block(record, f"the VM could not run the {step} step {infra[step]} times in a "
                                   "row; check `factory doctor` and the VM before retrying")
            return True
        if infra.pop(step, None) is not None:
            self.store.save_record(record)
        return False

    def bump_attempt(self, record: dict[str, Any], step: str) -> bool:
        """Count an attempt before it runs; False once the retry limit is exhausted."""
        attempts = record.setdefault("attempts", {})
        attempts[step] = attempts.get(step, 0) + 1
        self.store.save_record(record)
        if attempts[step] > self.cfg.max_attempts:
            self.block(record, f"{step} did not succeed after {self.cfg.max_attempts} attempts")
            return False
        return True

    def labels_apply(self) -> list[str]:
        existing = {label["name"] for label in self.gh.list_labels()}
        created = []
        for name, (color, description) in FACTORY_LABELS.items():
            if name not in existing:
                self.gh.create_label(name, color, description)
                created.append(name)
        return created


def _strings(value: Any) -> list[str]:
    if isinstance(value, str):
        return [value]
    if isinstance(value, list):
        return [s for v in value for s in _strings(v)]
    if isinstance(value, dict):
        return [s for v in value.values() for s in _strings(v)]
    return []


def _blocked_from_proposal(record: dict[str, Any]) -> bool:
    """A record blocked while its proposal waited for approval (older records carry only the
    history)."""
    if record.get("blocked_from"):
        return record["blocked_from"] == "proposed"
    history = record.get("history") or []
    return (len(history) >= 2 and history[-1].get("state") == "blocked"
            and history[-2].get("state") == "proposed" and bool(record.get("revisions")))


def last_active_state(record: dict[str, Any]) -> str | None:
    """The pipeline step a blocked task stopped in, from its history (tasks blocked before the
    step was recorded)."""
    for entry in reversed(record.get("history") or []):
        if entry.get("state") in ACTIVE_STATES:
            return entry["state"]
    return None


def _transient(error: Exception) -> bool:
    """Outages and timeouts are retried on the next tick and never block a work order."""
    import subprocess

    from .github import GitHubError

    from .gitops import GitError

    if isinstance(error, (OSError, TimeoutError, subprocess.TimeoutExpired)):
        return True
    if isinstance(error, GitError):
        return error.transient
    return isinstance(error, GitHubError) and (error.status == 0 or error.status >= 500
                                               or error.status == 429 or error.rate_limited)


_DATE_LIKE = re.compile(r"^\d{4}-\d{2}-\d{2}([T ][0-9:.]+)?(Z|[+-]\d{2}:?\d{2})?$")


def _shape(value: Any) -> Any:
    if isinstance(value, dict):
        return {k: _shape(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_shape(v) for v in value]
    return type(value).__name__


def _changed_strings(a: Any, b: Any) -> list[str]:
    if isinstance(a, dict):
        return [s for k in a for s in _changed_strings(a[k], b[k])]
    if isinstance(a, list):
        return [s for x, y in zip(a, b) for s in _changed_strings(x, y)]
    return [b] if isinstance(b, str) and a != b else []


def _same_json_shape(old: bytes, new: bytes) -> bool:
    """A refreshed credential keeps the exact nested structure (list lengths included) and value
    types, and every changed string looks like a token or a timestamp. That stops an agent from
    planting ordinary words that would then be redacted everywhere as 'secrets'."""
    from .secrets import token_like

    try:
        a, b = json.loads(old), json.loads(new)
    except ValueError:
        text = new.decode("utf-8", "replace").strip()
        return not old.strip().startswith((b"{", b"[")) and len(new) < 100_000 and token_like(text)
    if _shape(a) != _shape(b):
        return False
    return all(token_like(s) or _DATE_LIKE.match(s) for s in _changed_strings(a, b))


def safe_branch(wo_id: str, revision: int) -> str:
    branch = f"factory/{wo_id.lower()}-r{revision}"
    if not re.match(r"^factory/ost-\d{4,6}-r\d+$", branch):
        raise ValueError("invalid branch")
    return branch


def author_trailers(families: list[str]) -> str:
    return "\n".join(f"Co-authored-by: {CO_AUTHORS[f]}" for f in families if f in CO_AUTHORS)

