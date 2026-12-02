"""Implementation pipeline for approved work orders (mixin for Orchestrator).

approved -> developing -> verifying -> publishing -> reviewing -> (developing ...)* ->
awaiting_ci -> ready. Each state is persisted before its side effects, and each step can be
repeated safely after a crash.
"""

from __future__ import annotations

import json
import re
import time
from typing import Any

from . import render
from .agents import adapter_for
from .backend import RunRequest
from .clock import iso, parse_github_time
from .gitops import GitError, MergeConflict
from .policy import touches_prefix, validate_name_status, validate_patch
from .prompts import develop_inputs, review_inputs
from .schemas import SchemaError, validate as validate_schema
from .workorder import WorkOrderError, is_sensitive

DEVELOP_ORDER = ("claude", "codex", "gemini")
BLOCKING = ("critical", "high", "medium")
OK_CONCLUSIONS = ("success", "neutral", "skipped")


class PipelineMixin:
    # Helpers -----------------------------------------------------------------------------
    def _work_order(self, record: dict[str, Any]) -> dict[str, Any] | None:
        try:
            return self.approved_work_order(record)
        except (WorkOrderError, OSError, ValueError) as error:
            self.block(record, f"approved work order cannot be verified: {error}")
            return None

    def _author(self) -> tuple[str, str]:
        return self.cfg.git_author_name, self.cfg.git_author_email

    def _bundle(self, record: dict[str, Any], head: str):
        task = record["task"]
        # One file per commit: the verify and the review of one change may run at the same time.
        path = self.cfg.staging_dir / "bundles" / f"{record['work_order'].lower()}-{head[:12]}.bundle"
        self.git.bundle(task["branch"], head, path)
        # Bundles of earlier commits are removed once nothing can still be copying them.
        cutoff = time.time() - 6 * 3600
        for old in path.parent.glob(f"{record['work_order'].lower()}-*.bundle"):
            try:
                if old != path and old.stat().st_mtime < cutoff:
                    old.unlink()
            except OSError:
                pass
        return path

    def _pr_body(self, record: dict[str, Any], work_order: dict[str, Any]) -> str:
        task = record["task"]
        approval = record["approval"]
        reviews = task.get("reviews") or {}
        review_lines = [f"- {family}: {r['verdict']} at `{r['sha']}`" for family, r in reviews.items()]
        sensitive = bool(task.get("sensitive")) or work_order["risk_level"] == "high"
        missing = task.get("missing_reviewers") or []
        parts = [
            f"Work order **{record['work_order']}** revision {approval['revision']} for "
            f"#{record['issue']}.",
            "> [!WARNING]\n> This change touches a protected area (timing, rules, results, "
            "persistence, device input or audit). Every available independent reviewer reviews it, "
            "and the maintainer must review it carefully."
            if sensitive else "",
            f"> [!NOTE]\n> Not reviewed by {', '.join(missing)} (unavailable). "
            "Ask for that review before merging if you want it." if missing else "",
            f"- Approved content hash: `{approval['sha256']}`\n"
            f"- Approval: maintainer ID {approval['maintainer_id']}, comment {approval['comment_id']}\n"
            f"- Developer: {task.get('developer') or 'not assigned'}\n"
            f"- State: {record['state']}\n"
            f"- Head: `{task.get('head_sha')}`",
            "Objective:\n" + render.fence(work_order["objective"], 4000),
            "Reviews:\n" + ("\n".join(review_lines) if review_lines else "none yet"),
            "This pull request is maintained by the OpenSkiTime factory. It is never merged "
            "automatically; the maintainer reviews and merges it.",
        ]
        return render.comment(*parts)

    def _update_pr(self, record: dict[str, Any], work_order: dict[str, Any]) -> None:
        task = record["task"]
        if task.get("pr_number"):
            try:
                self.gh.update_pull(task["pr_number"], self.safe_body(self._pr_body(record, work_order)))
            except Exception as error:  # noqa: BLE001 - the body is informational
                self.audit.event("pr_update_failed", work_order=record["work_order"], error=str(error))

    def _conflicting(self, record: dict[str, Any], work_order: dict[str, Any]) -> str | None:
        """Another open task that already changed a file this work order names explicitly.

        Folders never make a task wait: parallel tasks in one folder usually change different
        files, and when GitHub reports a conflict the factory merges master into the branch
        (sync_with_master). Changelog files merge without conflicts and never count."""
        mine = {p.lower() for p in work_order["allowed_paths"]
                if not p.endswith("/") and not _is_changelog(p)}
        if not mine:
            return None
        for other in self.store.records():
            if other["work_order"] == record["work_order"] or other["state"] not in (
                    "developing", "verifying", "publishing", "reviewing", "checking", "awaiting_ci",
                    "ready"):
                continue
            if other["state"] == "ready":
                pull = (other.get("task") or {}).get("pr_number")
                if not pull or self.gh.get_pull(pull).get("state") != "open":
                    continue  # merged or closed: no longer a conflict
            task = other.get("task") or {}
            if not (task.get("base_sha") and task.get("head_sha")):
                continue
            try:
                theirs = {p.lower() for _s, p in self.git.changed_files(task["base_sha"],
                                                                        task["head_sha"])}
            except GitError:
                continue
            if mine & theirs:
                return other["work_order"]
        return None

    # Master sync -------------------------------------------------------------------------
    MASTER_CHECK_SECONDS = 600

    def sync_ready(self, record: dict[str, Any]) -> bool:
        return self.sync_with_master(record)

    def sync_with_master(self, record: dict[str, Any]) -> bool:
        """When GitHub reports that the pull request conflicts with master (another change was
        merged first), merge master into the task branch. Changelog entries are combined; any
        other conflict stops the task for the maintainer. Checked every ten minutes."""
        task = record.get("task") or {}
        if not task.get("pr_number") or self.dry_run:
            return False
        now = self.clock.now()
        if task.get("pending_merge") and self._adopt_pending_merge(record):
            return True
        last = task.get("master_checked_at")
        if last and (now - parse_github_time(last)).total_seconds() < self.MASTER_CHECK_SECONDS:
            return False
        task["master_checked_at"] = iso(now)
        self.store.save_record(record)
        pull = self.gh.get_pull(task["pr_number"])
        if record["state"] == "ready" and (pull.get("merged") or pull.get("merged_at")):
            # Done: the record leaves every poll (comments, master sync, conflict checks).
            self.set_state(record, "merged", f"pull request #{task['pr_number']} merged")
            return True
        if pull.get("state") != "open" or pull.get("mergeable_state") != "dirty":
            return False
        work_order = self._work_order(record)
        if work_order is None:
            return True
        self.git.fetch()
        base = self.git.rev(f"origin/{self.cfg.base_branch}")
        # Recorded before the push, so a crash after it can adopt the pushed merge commit.
        task["pending_merge"] = {"base": base, "head": task["head_sha"]}
        self.store.save_record(record)
        try:
            head = self.git.merge_base_branch(
                task["branch"], task["head_sha"], base, self._merge_message(record, task),
                self._author(), self._merge_validator(work_order))
        except MergeConflict as conflict:
            task.pop("pending_merge", None)
            self.block(record, f"the pull request conflicts with {self.cfg.base_branch}",
                       [f"conflict: {p}" for p in conflict.paths[:30]]
                       + ["Resolve the conflict in the pull request yourself, or revoke this work "
                          "order and approve a new revision that starts from the current master."])
            return True
        # Any other git error (a push that may have reached GitHub before the connection broke)
        # keeps pending_merge: the next tick adopts the pushed merge or clears the record.
        self._finish_merge(record, head, base)
        return True

    def _merge_message(self, record: dict[str, Any], task: dict[str, Any]) -> str:
        return (f"{record['work_order']}: merge {self.cfg.base_branch} into the task branch\n\n"
                f"Work-Order: {record['work_order']} r{task['revision']} sha256:{task['sha256']}\n")

    def _merge_validator(self, work_order: dict[str, Any]):
        return lambda entries: validate_name_status(entries, work_order, self.cfg.policy)

    def _finish_merge(self, record: dict[str, Any], head: str, base: str) -> None:
        """Persist the merged head first; only then tell the maintainer."""
        task = record["task"]
        old = task["head_sha"]
        task["head_sha"] = head
        task["base_sha"] = base
        # The branch now starts from the new master: verification compares with that.
        task.pop("verified_sha", None)
        task["ci_since"] = iso(self.clock.now())
        task.pop("pending_merge", None)
        self.audit.event("master_merged", work_order=record["work_order"], old=old, sha=head,
                         base=base)
        self.set_state(record, "awaiting_ci", f"merged {self.cfg.base_branch} to resolve a conflict")
        self.post(task["pr_number"],
                  f"Merged `{self.cfg.base_branch}` (`{base}`) into this branch because GitHub "
                  "reported a conflict with it. Changelog entries from both sides were kept; no "
                  f"other line conflicted. The reviewed change (reviews of `{old}`) is otherwise "
                  f"unchanged. Required checks run again on `{head}`.")

    def _adopt_pending_merge(self, record: dict[str, Any]) -> bool:
        """After an interrupted master sync: adopt the pushed commit only if it is exactly the
        factory's merge of the recorded base into the recorded head: same parents and message,
        and the same tree as the merge repeated here."""
        task = record["task"]
        pending = task["pending_merge"]
        remote = self.git.remote_sha(task["branch"])
        if remote and remote != task["head_sha"] and pending.get("head") == task["head_sha"]:
            self.git.fetch()
            parents = self.git.git("rev-list", "--parents", "-n", "1", remote).split()[1:]
            work_order = self._work_order(record)
            if work_order is None:
                return True
            if (parents == [task["head_sha"], pending["base"]]
                    and self.git.head_message(remote).strip() == self._merge_message(record, task).strip()):
                try:
                    expected = self.git.merge_base_branch(
                        task["branch"], task["head_sha"], pending["base"],
                        self._merge_message(record, task), self._author(),
                        self._merge_validator(work_order), push=False)
                except GitError:
                    expected = None
                if expected and self.git.rev_tree(expected) == self.git.rev_tree(remote):
                    self._finish_merge(record, remote, pending["base"])
                    return True
        task.pop("pending_merge", None)
        self.store.save_record(record)
        return False

    # Start -------------------------------------------------------------------------------
    def start(self, record: dict[str, Any]) -> bool:
        work_order = self._work_order(record)
        if work_order is None:
            return True
        if self.dry_run:
            self.audit.event("dry_run_skip", work_order=record["work_order"],
                             action="would start implementation")
            return False
        conflict = self._conflicting(record, work_order)
        if conflict:
            self.audit.event("task_waiting", work_order=record["work_order"], conflict=conflict)
            return False
        developer = self.pick_family("develop", order=DEVELOP_ORDER,
                                     exclude=self._developers_without_reviewer())
        if developer is None:
            return False
        from .orchestrator import safe_branch

        approval = record["approval"]
        task = record.get("task") or {}
        if not task.get("branch"):
            task = {
                "revision": approval["revision"], "sha256": approval["sha256"],
                "branch": safe_branch(record["work_order"], approval["revision"]),
                "base_sha": None, "head_sha": None, "pr_number": None, "pr_node_id": None,
                "developer": developer, "contributors": [], "reviewers": [], "reviews": {},
                "iteration": 0, "verify_failures": 0, "findings": [], "verification_log": None,
                "pending_patch": None, "pending_run": None, "e2e": bool(work_order["desktop_e2e"]),
            }
            record["task"] = task
            self.store.save_record(record)
        self.git.fetch()
        if not task.get("base_sha"):
            task["base_sha"] = self.git.rev(f"origin/{self.cfg.base_branch}")
            self.store.save_record(record)
        if not task.get("head_sha"):
            message = (f"{record['work_order']}: start work order revision {approval['revision']}\n\n"
                       f"Work-Order: {record['work_order']} r{approval['revision']} "
                       f"sha256:{approval['sha256']}\n")
            task["head_sha"] = self.git.start_branch(task["branch"], task["base_sha"], message,
                                                     self._author())
            self.store.save_record(record)
        if not task.get("pr_number"):
            existing = self.gh.find_open_pull(task["branch"])
            if existing is None:
                title = render.clean(f"[{record['work_order']}] {work_order['title']}", 200)
                title = title.replace("\n", " ")
                existing = self.gh.create_pull(self.safe_body(title), task["branch"],
                                               self.cfg.base_branch,
                                               self.safe_body(self._pr_body(record, work_order)))
                self.audit.event("draft_pr_created", work_order=record["work_order"],
                                 pr=existing.get("number"))
            task["pr_number"] = existing.get("number")
            task["pr_node_id"] = existing.get("node_id")
            self.store.save_record(record)
        self.audit.event("agent_assigned", work_order=record["work_order"], family=task["developer"],
                         role="develop")
        self.set_state(record, "developing", f"assigned to {task['developer']}")
        return True

    def _developers_without_reviewer(self) -> set[str]:
        """A family cannot develop if no other family could review its work."""
        excluded = set()
        for family in DEVELOP_ORDER:
            reviewers = [r for r in self.cfg.reviewers if r != family and
                         self.cfg.family(r).enabled and "review" in self.cfg.family(r).roles]
            if not reviewers:
                excluded.add(family)
        return excluded

    # Develop -----------------------------------------------------------------------------
    def develop(self, record: dict[str, Any]) -> bool:
        work_order = self._work_order(record)
        if work_order is None:
            return True
        task = record["task"]
        family = task["developer"]
        if not self.family_ready(family, "develop"):
            if task["contributors"] or self.family_ready(family, "develop", ignore_busy=True):
                # Keep the author family (or wait while it runs in another VM).
                return False  # keep the same author family; wait for its cooldown
            alternative = self.pick_family("develop", order=DEVELOP_ORDER,
                                           exclude={family} | self._developers_without_reviewer())
            if alternative is None:
                return False
            self.audit.event("developer_swapped", work_order=record["work_order"], old=family,
                             new=alternative, reason="unavailable before any contribution")
            task["developer"] = family = alternative
            self.store.save_record(record)
        if not self.bump_attempt(record, "develop"):
            return True
        adapter = adapter_for(self.cfg.family(family))
        env, files = self.credentials_for(family)
        timeout = self.cfg.timeouts.develop
        run_id = self.run_id(record, "develop")
        request = RunRequest(
            run_id=run_id, role="develop", family=family, head_sha=task["head_sha"],
            base_sha=task["head_sha"], bundle=self._bundle(record, task["head_sha"]),
            files=develop_inputs(work_order, task.get("findings") or None,
                                 task.get("verification_log")),
            profile=f"llm-{family}", timeout=timeout, command=adapter.command("develop", timeout),
            secret_env=env, credential_files=files, collect_patch=True)
        result = self.execute(record, request)
        record = self.store.load_record(record["work_order"]) or record
        task = record["task"]
        if self.refund_if_not_agent_fault(record, "develop", result.status):
            return True
        if result.status != "ok":
            self.audit.event("develop_failed", work_order=record["work_order"], status=result.status)
            return True
        text = result.outputs.get("agent-output.txt", b"").decode("utf-8", "replace")
        try:
            completion = validate_schema("completion", adapter.parse(text))
        except SchemaError as error:
            self.audit.event("agent_output_invalid", work_order=record["work_order"],
                             role="develop", error=str(error))
            return True
        if self.leaks(text, completion):
            self.audit.event("agent_output_secret", work_order=record["work_order"], role="develop")
            completion = self.redact_value(completion)
        if completion["status"] == "blocked":
            self.block(record, "the developer reported that the work order cannot be completed",
                       [completion["blocker"]] + completion["out_of_scope"])
            return True
        try:
            patch = result.outputs.get("patch.diff", b"").decode("utf-8")
        except UnicodeDecodeError:
            self.block(record, "the patch is not valid UTF-8 text")
            return True
        changes, violations = validate_patch(patch, work_order, self.cfg.policy, self.matcher)
        if violations:
            self.audit.event("policy_violation", work_order=record["work_order"], run_id=run_id,
                             violations=violations[:50])
            self.block(record, "the agent's change violates the factory policy", violations[:50])
            return True
        name = f"patch-{run_id}.diff"
        self.store.artifact_path(record["work_order"], name).write_text(patch, encoding="utf-8",
                                                                         newline="")
        task["pending_patch"] = name
        task["pending_run"] = run_id
        task["completion"] = {"summary": completion["summary"][:2000],
                              "learnings": completion["learnings"][:5],
                              "out_of_scope": completion["out_of_scope"][:20],
                              "test_result": completion["test_result"]}
        task["e2e"] = bool(task.get("e2e")) or bool(work_order["desktop_e2e"]) or touches_prefix(
            changes, self.cfg.policy.desktop_e2e_prefixes)
        record["attempts"]["develop"] = 0
        # Once a task has published an unverified commit it stays on the parallel check (which
        # also runs with one VM), so that commit is never the baseline of a verification.
        if getattr(self, "parallel", False) or task.get("parallel_check"):
            # With several VMs the change is published first and then verified and reviewed at
            # the same time (state "checking"); the pull request stays a draft meanwhile.
            task["parallel_check"] = True
            self.set_state(record, "publishing", f"patch from {family} passed policy validation")
            return True
        task["parallel_check"] = False
        self.set_state(record, "verifying", f"patch from {family} passed policy validation")
        return True

    # Verify ------------------------------------------------------------------------------
    def verify_request(self, record: dict[str, Any], run_id: str, head: str, patch: bytes,
                       e2e: bool | None = None) -> RunRequest:
        """The VM job that applies `patch` to `head`, builds and runs the tests (also `replay`)."""
        task = record["task"]
        phases: tuple[tuple[str, str], ...] = (("restore", "restore"), ("test", "none"))
        timeout = self.cfg.timeouts.verify
        if task.get("e2e") if e2e is None else e2e:
            phases += (("e2e", "none"),)
            # A failed real-window run is repeated on the unpatched commit (see _verify_summary).
            timeout += 2 * self.cfg.timeouts.e2e
        return RunRequest(
            run_id=run_id, role="verify", family=None, head_sha=head, base_sha=head,
            bundle=self._bundle(record, head), files={"patch.diff": patch}, profile="restore",
            timeout=timeout, phases=phases)

    def review_request(self, record: dict[str, Any], work_order: dict[str, Any], run_id: str,
                       family: str, changed: list[str]) -> RunRequest:
        """The read-only VM job in which `family` reviews the task head (also `replay`)."""
        task = record["task"]
        head = task["head_sha"]
        adapter = adapter_for(self.cfg.family(family))
        env, files = self.credentials_for(family)
        timeout = self.cfg.timeouts.review
        # A follow-up round: the same family reviewed an earlier commit of this branch.
        earlier = task["reviews"].get(family) or {}
        previous = incremental = None
        if earlier.get("sha") and earlier["sha"] != head and earlier.get("base") == task["base_sha"]:
            try:
                incremental = self.git.diff(earlier["sha"], head)
                previous = {"commit": earlier["sha"], "verdict": earlier.get("verdict"),
                            "summary": earlier.get("summary", ""),
                            "findings": earlier.get("findings", [])}
            except GitError:
                previous = incremental = None  # e.g. the earlier commit is gone: a full review
        return RunRequest(
            run_id=run_id, role="review", family=family,
            head_sha=head, base_sha=task["base_sha"], bundle=self._bundle(record, head),
            files=review_inputs(work_order, changed, self.git.diff(task["base_sha"], head),
                                file_tools_only=family == "gemini", previous=previous,
                                incremental=incremental),
            profile=f"llm-{family}", timeout=timeout,
            command=adapter.command("review", timeout), secret_env=env, credential_files=files)

    def check(self, record: dict[str, Any]) -> bool:
        """One VM: the halves of a parallel check run one after the other."""
        if self.verify_due(record):
            self.verify(record)
            return True  # a VM job ran: the tick ends here, as for every other step
        return self.review(record)

    def verify_due(self, record: dict[str, Any]) -> bool:
        """A published change in "checking" whose verification has not finished yet."""
        task = record.get("task") or {}
        return record.get("state") == "checking" and (task.get("check_verify") or {}).get("sha") != task.get("head_sha")

    def verify(self, record: dict[str, Any]) -> bool:
        work_order = self._work_order(record)
        if work_order is None:
            return True
        task = record["task"]
        checking = record["state"] == "checking"
        if checking and not self.verify_due(record):
            return self._conclude_checking(record, work_order)
        if not self.bump_attempt(record, "verify"):
            return True
        published = task["head_sha"]
        if checking:
            # The change is already published. Everything since the last commit that passed
            # verification is verified on that commit, so an unverified (perhaps broken) commit
            # never becomes the baseline that explains a failure away.
            base = task.get("verified_sha") or task["base_sha"]
            patch = self.git.binary_diff(base, published)
        else:
            base = task["head_sha"]
            patch = self.store.artifact_path(record["work_order"], task["pending_patch"]).read_bytes()
        request = self.verify_request(record, self.run_id(record, "verify"), base, patch)
        result = self.execute(record, request)
        record = self.store.load_record(record["work_order"]) or record
        task = record["task"]
        if checking and (record["state"] != "checking" or task["head_sha"] != published):
            # Checked before anything is written: the other half may have stopped the record.
            self.audit.event("verify_discarded", work_order=record["work_order"],
                             reason="the change moved on while it was verified")
            return True
        if self.refund_if_not_agent_fault(record, "verify", result.status):
            return True
        if result.status == "timeout":
            return True
        # The environment's real-window failure seen earlier for this task: it explains the same
        # failure when the commit without the patch cannot run the suite at all.
        summary = _verify_summary(result.outputs.get("verify.json", b""),
                                  known_e2e_failure=known_e2e_failure(task))
        if summary["e2e_preexisting_failure"]:
            task["known_e2e_failure"] = summary["e2e_preexisting_failure"]
        if checking:
            passed = result.status == "ok" and summary["passed"]
            record["attempts"]["verify"] = 0
            task["check_verify"] = {"sha": published, "passed": passed, "base": base}
            if passed:
                task["verified_sha"] = published
                task["verification"] = summary
                task["verification_log"] = None
            else:
                log = result.outputs.get("log.txt", b"").decode("utf-8", "replace")[-12_000:]
                task["verification_log"] = json.dumps(summary) + "\n" + log
            self.store.save_record(record)
            self.audit.event("verify_result", work_order=record["work_order"], sha=published,
                             passed=passed)
            return self._conclude_checking(record, work_order)
        if result.status == "ok" and summary["passed"]:
            record["attempts"]["verify"] = 0
            task["verification_log"] = None
            task["verification"] = summary
            self.set_state(record, "publishing", "independent build and tests passed")
            return True
        task["verify_failures"] = task.get("verify_failures", 0) + 1
        log = result.outputs.get("log.txt", b"").decode("utf-8", "replace")[-12_000:]
        task["verification_log"] = json.dumps(summary) + "\n" + log
        record["attempts"]["verify"] = 0
        if task["verify_failures"] > self.cfg.max_verify_failures:
            self.block(record, "independent verification failed repeatedly",
                       [json.dumps(summary)])
            return True
        self.set_state(record, "developing", "independent verification failed; returning to developer")
        return True

    # Publish -----------------------------------------------------------------------------
    def publish(self, record: dict[str, Any]) -> bool:
        work_order = self._work_order(record)
        if work_order is None:
            return True
        if self.dry_run:
            return False
        task = record["task"]
        from .orchestrator import author_trailers

        remote = self.git.remote_sha(task["branch"])
        if remote != task["head_sha"]:
            if remote:
                self.git.fetch()
            patch_path = self.store.artifact_path(record["work_order"], task["pending_patch"])
            adoptable = bool(remote) and self.git.is_commit_of_patch(
                remote, task["head_sha"], patch_path, f"Factory-Run: {task['pending_run']}")
            if adoptable:
                new_head = remote  # our own commit, pushed just before a crash
            else:
                self.block(record, "the task branch changed outside the factory")
                return True
        else:
            contributors = sorted(set(task["contributors"]) | {task["developer"]})
            message = (
                f"{record['work_order']}: {work_order['title']}\n\n"
                f"{work_order['objective']}\n\n"
                f"Work-Order: {record['work_order']} r{task['revision']} sha256:{task['sha256']}\n"
                f"Factory-Run: {task['pending_run']}\n"
                f"{author_trailers(contributors)}\n"
            )
            patch_path = self.store.artifact_path(record["work_order"], task["pending_patch"])
            new_head = self.git.apply_and_commit(
                task["branch"], task["head_sha"], patch_path, message, self._author(),
                lambda entries: validate_name_status(entries, work_order, self.cfg.policy))
        parallel_check = bool(task.get("parallel_check"))
        if parallel_check:
            task["check_verify"] = None
        task["head_sha"] = new_head
        if task["developer"] not in task["contributors"]:
            task["contributors"].append(task["developer"])
        task["pending_patch"] = None
        task["findings"] = []
        record["attempts"]["publish"] = 0
        self.audit.event("published", work_order=record["work_order"], sha=new_head)
        self.set_state(record, "checking" if parallel_check else "reviewing",
                       f"published {new_head[:12]}")
        self._update_pr(record, work_order)
        return True

    # Review ------------------------------------------------------------------------------
    def _eligible_reviewers(self, task: dict[str, Any]) -> list[str]:
        return [f for f in self.cfg.reviewers if f not in task["contributors"]
                and self.cfg.family(f).enabled and "review" in self.cfg.family(f).roles]

    def _required_reviewers(self, record, work_order, changed: list[str]) -> list[str]:
        task = record["task"]
        eligible = self._eligible_reviewers(task)
        pinned = [r for r in task.get("reviewers") or [] if r in eligible]
        sensitive = work_order["risk_level"] == "high" or any(
            is_sensitive(p, self.cfg.policy) for p in changed)
        # Running in another VM is not "unavailable": the review waits for it.
        ready = [f for f in eligible if self.family_ready(f, "review", ignore_busy=True)]
        if sensitive:
            # Every independent family reviews protected changes when it can (AGENTS.md: both
            # reviewers when possible). A family that is unavailable (cooldown, budget) is
            # recorded as missing instead of stopping the work; the maintainer sees it in the PR.
            head = task["head_sha"]
            done = [f for f in eligible if (task["reviews"].get(f) or {}).get("sha") == head]
            required = [f for f in eligible if f in ready or f in done] or eligible[:1]
        elif pinned:
            required = pinned[:1]
        else:
            required = (ready or eligible)[:1]
        missing = [f for f in eligible if f not in required] if sensitive else []
        if (required, sensitive, missing) != (task.get("reviewers"), task.get("sensitive"),
                                              task.get("missing_reviewers")):
            task["reviewers"] = required
            task["sensitive"] = sensitive
            task["missing_reviewers"] = missing
            self.store.save_record(record)
        return required

    def review(self, record: dict[str, Any]) -> bool:
        work_order = self._work_order(record)
        if work_order is None:
            return True
        task = record["task"]
        head = task["head_sha"]
        changed = [path for _status, path in self.git.changed_files(task["base_sha"], head)]
        reviewers = self._required_reviewers(record, work_order, changed)
        if not reviewers:
            self.block(record, "no independent reviewer from another model family is available")
            return True
        pending = [f for f in reviewers if (task["reviews"].get(f) or {}).get("sha") != head]
        if not pending:
            if record["state"] == "checking":
                return self._conclude_checking(record, work_order)
            return self._conclude_review(record, work_order)
        family = next((f for f in pending if self.family_ready(f, "review")), None)
        if family is None and any(self.family_ready(f, "review", ignore_busy=True) for f in pending):
            return False  # the reviewer runs in another VM; wait for it
        if family is None:
            # Swap only an unavailable reviewer, never because of what a reviewer found.
            spare = [f for f in self._eligible_reviewers(task)
                     if f not in reviewers and self.family_ready(f, "review")]
            stuck = pending[0]
            if spare and not (task["reviews"].get(stuck) or {}).get("sha"):
                task["reviewers"] = [spare[0] if f == stuck else f for f in reviewers]
                self.audit.event("reviewer_swapped", work_order=record["work_order"], old=stuck,
                                 new=spare[0], reason="unavailable")
                self.store.save_record(record)
            return False
        if not self.bump_attempt(record, "review"):
            return True
        adapter = adapter_for(self.cfg.family(family))
        request = self.review_request(record, work_order, self.run_id(record, f"review-{family}"),
                                      family, changed)
        result = self.execute(record, request)
        record = self.store.load_record(record["work_order"]) or record
        task = record["task"]
        if record["state"] not in ("reviewing", "checking") or task["head_sha"] != head:
            # Checked before anything is written or posted: the record moved on meanwhile.
            self.audit.event("review_discarded", work_order=record["work_order"], family=family,
                             reason="the work order moved on")
            return True
        if self.refund_if_not_agent_fault(record, "review", result.status):
            return True
        if result.status != "ok":
            return True
        text = result.outputs.get("agent-output.txt", b"").decode("utf-8", "replace")
        try:
            review = validate_schema("review", adapter.parse(text))
        except SchemaError as error:
            self.audit.event("agent_output_invalid", work_order=record["work_order"], role="review",
                             error=str(error))
            return True
        if self.leaks(text, review):
            # Never store, publish or forward to another family's VM a review that carries a
            # credential; the attempt counts and the review runs again.
            self.audit.event("review_discarded", work_order=record["work_order"], family=family,
                             reason="output contained a secret")
            self.post(task["pr_number"], f"OpenSkiTime factory review: {family} at {head}",
                      "The review output looked like it contained a secret and was discarded.")
            return True
        if family in task["contributors"] or task["head_sha"] != head or record["state"] not in (
                "reviewing", "checking"):
            self.audit.event("review_discarded", work_order=record["work_order"], family=family,
                             reason="same family, head moved or the work order moved on")
            return True
        findings = normalize_findings(review["findings"], changed)
        verdict = review["verdict"]
        if any(f["severity"] in ("critical", "high") for f in findings):
            verdict = "request_changes"
        task["reviews"][family] = {"sha": head, "base": task["base_sha"], "verdict": verdict, "findings": findings,
                                   "summary": review["summary"][:2000]}
        record["attempts"]["review"] = 0
        self.store.save_record(record)
        self.audit.event("review_result", work_order=record["work_order"], family=family, sha=head,
                         verdict=verdict, findings=len(findings))
        self.post(task["pr_number"],
                  f"OpenSkiTime factory review: {family} at {head}\nverdict: {verdict.upper()}",
                  "AI-generated review (untrusted input; the factory validates it against the "
                  "approved scope):",
                  render.fence(_findings_text(review["summary"], findings), 30_000))
        self._update_pr(record, work_order)
        if record["state"] == "checking":
            self._conclude_checking(record, work_order)
        return True

    def _conclude_checking(self, record: dict[str, Any], work_order: dict[str, Any]) -> bool:
        """Both halves of a parallel check are in: verification of the patch and every required
        review of the published head. Waits (False) until then."""
        record = self.store.load_record(record["work_order"]) or record
        task = record["task"]
        if record["state"] != "checking":
            return False
        head = task["head_sha"]
        verified = task.get("check_verify") or {}
        reviewers = task.get("reviewers") or []
        if verified.get("sha") != head or not reviewers or any(
                (task["reviews"].get(f) or {}).get("sha") != head for f in reviewers):
            return False
        if not verified.get("passed"):
            task["verify_failures"] = task.get("verify_failures", 0) + 1
            if task["verify_failures"] > self.cfg.max_verify_failures:
                self.block(record, "independent verification failed repeatedly",
                           [(task.get("verification_log") or "")[:2000]])
                return True
            # The developer gets the failing log and the reviews of the same change at once.
            task["findings"] = self._blocking_findings(task, head)[:30]
            self.set_state(record, "developing", "independent verification failed; returning to developer")
            return True
        return self._conclude_review(record, work_order)

    def _blocking_findings(self, task: dict[str, Any], head: str) -> list[dict[str, Any]]:
        current = [task["reviews"][f] for f in task.get("reviewers") or []
                   if (task["reviews"].get(f) or {}).get("sha") == head]
        blocking = [f for r in current for f in r["findings"] if f["severity"] in BLOCKING]
        for review in current:
            if review["verdict"] == "request_changes" and not any(
                    f["severity"] in BLOCKING for f in review["findings"]):
                blocking.append({"severity": "medium", "file": "general", "line": 0,
                                 "title": "The reviewer requested changes",
                                 "failure_scenario": review.get("summary", "")[:2000],
                                 "recommendation": "Address the reviewer's summary."})
        return blocking

    def _conclude_review(self, record: dict[str, Any], work_order: dict[str, Any]) -> bool:
        task = record["task"]
        head = task["head_sha"]
        blocking = self._blocking_findings(task, head)
        severe = [f for f in blocking if f["severity"] in ("critical", "high")]
        if not blocking:
            task["ci_since"] = iso(self.clock.now())
            self.set_state(record, "awaiting_ci", "independent review found no blocking defects")
            return True
        if task["iteration"] < self.cfg.max_review_iterations:
            task["iteration"] += 1
            task["findings"] = blocking[:30]
            self.set_state(record, "developing",
                           f"review iteration {task['iteration']}: {len(blocking)} findings to address")
            return True
        if severe:
            self.block(record, f"critical or high findings remain after {task['iteration']} review "
                       "iterations", [f"{f['severity']}: {f['file']}:{f['line']} {f['title']}"
                                      for f in severe[:20]])
            return True
        task["ci_since"] = iso(self.clock.now())
        task["remaining_findings"] = blocking[:30]
        self.set_state(record, "awaiting_ci", "only medium findings remain after the iteration limit")
        return True

    # CI ----------------------------------------------------------------------------------
    def check_ci(self, record: dict[str, Any]) -> bool:
        work_order = self._work_order(record)
        if work_order is None:
            return True
        task = record["task"]
        if self.sync_with_master(record):
            return True
        remote = self.git.remote_sha(task["branch"])
        if remote != task["head_sha"]:
            # Reviews and checks are bound to the published commit; a moved branch voids them.
            self.block(record, "the task branch changed after publishing; its review and checks "
                       "no longer apply to the pull request head")
            return True
        runs = self.gh.check_runs(task["head_sha"])
        latest: dict[str, dict[str, Any]] = {}
        for run in runs:
            name = run.get("name")
            if name and (name not in latest or run.get("id", 0) > latest[name].get("id", 0)):
                latest[name] = run
        failed, pending = [], []
        for name in self.cfg.required_checks:
            run = latest.get(name)
            if run is None or run.get("status") != "completed":
                pending.append(name)
            elif run.get("conclusion") not in OK_CONCLUSIONS:
                failed.append(f"{name}: {run.get('conclusion')}")
        if failed:
            self.audit.event("ci_result", work_order=record["work_order"], sha=task["head_sha"],
                             result="failure", failed=failed)
            if task["iteration"] >= self.cfg.max_review_iterations:
                self.block(record, "required CI checks failed", failed)
                return True
            task["iteration"] += 1
            task["findings"] = [{"severity": "high", "file": "general", "line": 0,
                                 "title": f"Required CI check failed: {f}",
                                 "failure_scenario": "GitHub Actions reported this check as failed "
                                 "on the published commit.",
                                 "recommendation": "Reproduce locally with the same test command "
                                 "and fix the cause within the work order scope."} for f in failed]
            self.set_state(record, "developing", "required CI checks failed")
            return True
        if pending:
            since = parse_github_time(task.get("ci_since") or iso(self.clock.now()))
            if (self.clock.now() - since).total_seconds() > self.cfg.timeouts.ci_hours * 3600:
                self.block(record, "required CI checks did not finish in time", pending)
                return True
            return False
        self.audit.event("ci_result", work_order=record["work_order"], sha=task["head_sha"],
                         result="success")
        if self.dry_run:
            return False
        if self.git.remote_sha(task["branch"]) != task["head_sha"]:
            self.block(record, "the task branch changed while CI was checked")
            return True
        if not task.get("marked_ready"):
            self.gh.mark_ready(task["pr_node_id"])
            task["marked_ready"] = True
        self.set_state(record, "ready", "independent review and CI passed")
        self.post(task["pr_number"], *self._ready_summary(record, work_order))
        self.audit.event("task_completed", work_order=record["work_order"], sha=task["head_sha"])
        return True

    def _ready_summary(self, record, work_order) -> list[str]:
        task = record["task"]
        reviews = "\n".join(f"- {family}: {task['reviews'][family]['verdict']} at commit "
                            f"`{task['reviews'][family]['sha']}`" for family in task["reviewers"])
        remaining = task.get("remaining_findings") or []
        completion = task.get("completion") or {}
        parts = [
            f"**Ready for maintainer review.** {render.plain(work_order['title'])}",
            f"- Developer: {', '.join(task['contributors'])}\n"
            f"- Independent review of commit `{task['head_sha']}`:\n{reviews}\n"
            f"- Required CI checks passed on `{task['head_sha']}`\n"
            f"- Review iterations: {task['iteration']}",
        ]
        preexisting = (task.get("verification") or {}).get("preexisting_failures") or []
        if preexisting:
            parts.append(f"{len(preexisting)} tests also fail without this change in the factory VM "
                         "(environment, not this change), so they were not counted against it:\n"
                         + render.fence("\n".join(preexisting), 6000))
        e2e_failure = (task.get("verification") or {}).get("e2e_preexisting_failure")
        if e2e_failure:
            parts.append("The real-window E2E suite also fails without this change in the factory VM, "
                         "with the same kind of failure, so it does not verify this change. Run it yourself if the "
                         "change affects the desktop workflow:\n" + render.fence(e2e_failure, 600))
        if task.get("missing_reviewers"):
            parts.append(f"This change touches a protected area, and {', '.join(task['missing_reviewers'])} "
                         "was unavailable for review. Ask for that review before merging if you want it.")
        if remaining:
            parts.append(f"{len(remaining)} medium findings were not resolved within the iteration "
                         "limit; see the review comments.")
        if work_order["human_verification"]:
            parts.append("Manual verification requested by the work order:\n"
                         + render.fence("\n".join(work_order["human_verification"]), 4000))
        if completion.get("learnings"):
            parts.append("Learnings proposed by the developer (curate into "
                         "docs/factory/learnings.md if useful):\n"
                         + render.fence("\n".join(completion["learnings"]), 3000))
        parts.append("The factory never merges. Merge, request changes, or revoke the work order.")
        return parts


def _is_changelog(path: str) -> bool:
    return path.rsplit("/", 1)[-1].lower().startswith("changelog")


def normalize_findings(findings: list[dict[str, Any]], changed: list[str]) -> list[dict[str, Any]]:
    changed_lower = {c.lower() for c in changed}
    result = []
    for finding in findings[:30]:
        item = {k: finding[k] for k in ("severity", "file", "line", "title", "failure_scenario",
                                        "recommendation")}
        file = item["file"].strip().replace("\\", "/")
        if file.lower() != "general" and file.lower() not in changed_lower:
            item["title"] = f"[outside the change: {file[:200]}] {item['title']}"
            file = "general"
        item["file"] = file
        result.append(item)
    return result


def _findings_text(summary: str, findings: list[dict[str, Any]]) -> str:
    lines = [f"Summary: {summary}", ""]
    if not findings:
        lines.append("No findings.")
    for f in findings:
        lines += [f"[{f['severity']}] {f['file']}:{f['line']} {f['title']}",
                  f"  Failure scenario: {f['failure_scenario']}",
                  f"  Recommendation: {f['recommendation']}", ""]
    return "\n".join(lines)


def _failure_kind(message: str) -> str:
    """A failure message with its numbers removed, for comparing where two runs stopped."""
    return re.sub(r"\d+", "#", message).strip()


def known_e2e_failure(task: dict[str, Any]) -> str | None:
    """The real-window failure an earlier verification of the task established as the
    environment's (kept even when a later run passes)."""
    return (task.get("known_e2e_failure")
            or (task.get("verification") or {}).get("e2e_preexisting_failure") or None)


def _verify_summary(raw: bytes, known_e2e_failure: str | None = None) -> dict[str, Any]:
    """Untrusted numbers from the VM, reduced to a small validated summary."""
    try:
        data = json.loads(raw.decode("utf-8")) if raw else {}
    except (UnicodeDecodeError, ValueError):
        data = {}
    def names(value: Any) -> list[str] | None:
        if not isinstance(value, list):
            return None
        return sorted({render.clean(v, 300) for v in value[:300] if isinstance(v, str) and v.strip()})

    phases: dict[str, Any] = {}
    passed = isinstance(data, dict) and bool(data)
    preexisting: list[str] = []
    new_failures: list[str] = []
    e2e_preexisting = ""
    for name in ("restore", "test", "e2e"):
        phase = data.get(name) if isinstance(data, dict) else None
        if phase is None:
            continue
        if not isinstance(phase, dict):
            passed = False
            continue
        item = {k: phase.get(k) for k in ("exit_code", "build_exit_code", "test_exit_code",
                                         "baseline_build_exit_code", "baseline_exit_code", "passed", "failed",
                                         "skipped")
                if isinstance(phase.get(k), int) and not isinstance(phase.get(k), bool)}
        phases[name] = item
        if name == "e2e":
            failure = render.clean(phase.get("failure"), 300) if isinstance(phase.get("failure"), str) else ""
            baseline = phase.get("baseline_failure")
            baseline = render.clean(baseline, 300) if isinstance(baseline, str) else None
            # The suite also fails without the patch, with the same kind of failure: the
            # environment's, not the change's. Numbers are ignored because the VM's failure point
            # varies between runs ("bib 3 selected", "bib 15 selected"); a different message
            # still counts against the change.
            # A suite that does not build is never the environment's fault.
            explained = (item.get("exit_code") not in (0, None) and bool(failure)
                         and not failure.startswith("build failed")
                         and item.get("baseline_exit_code") not in (0, None) and baseline is not None
                         and _failure_kind(baseline) == _failure_kind(failure))
            if (not explained and known_e2e_failure and failure
                    and item.get("exit_code") not in (0, None)
                    and not failure.startswith("build failed")
                    and item.get("baseline_exit_code") not in (0, None)
                    and (baseline is None or not baseline or baseline.startswith("build failed"))
                    and _failure_kind(failure) == _failure_kind(known_e2e_failure)):
                # The commit without the patch could not run the suite (for example it does not
                # build), so the comparison falls back to the environment failure that an
                # earlier verification of this task established.
                explained = True
            if explained:
                e2e_preexisting = failure
            elif item.get("exit_code") != 0:
                passed = False
            continue
        if name != "test":
            if item.get("exit_code") != 0:
                passed = False
            continue
        failed = names(phase.get("failed_tests")) or []
        baseline = names(phase.get("baseline_failed_tests"))
        build_ok = item.get("build_exit_code", item.get("exit_code")) == 0
        clean = item.get("failed", 0) == 0 and item.get("test_exit_code", item.get("exit_code")) == 0
        # Failures that also happen without the patch (on the same VM) are the environment's,
        # not the change's; they are reported to the maintainer but do not fail verification.
        explained = (baseline is not None and item.get("baseline_build_exit_code") == 0
                     and bool(failed) and len(failed) >= item.get("failed", 0)
                     and set(failed) <= set(baseline))
        if not build_ok or not (clean or explained):
            passed = False
        if baseline is not None:
            preexisting = sorted(set(failed) & set(baseline))
            new_failures = sorted(set(failed) - set(baseline))
        else:
            new_failures = failed
    if "test" not in phases:
        passed = False
    return {"passed": passed, "phases": phases, "preexisting_failures": preexisting,
            "new_failures": new_failures, "e2e_preexisting_failure": e2e_preexisting}

