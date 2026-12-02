"""Issue discovery, master CI health and restricted triage (mixin for Orchestrator)."""

from __future__ import annotations

import datetime as dt
import re
from typing import Any

from . import render
from .agents import adapter_for
from .backend import RunRequest
from .clock import parse_github_time
from .prompts import triage_inputs
from .schemas import SchemaError, validate as validate_schema
from .workorder import DEFAULT_CONSTRAINTS, WorkOrderError, work_order_id

def specification_text(text: str) -> str:
    """Issue text as a work order field: invisible and control characters removed (they could
    hide content from the maintainer) and command look-alikes neutralized, so it validates and
    renders exactly as hashed."""
    import re
    import unicodedata

    text = unicodedata.normalize("NFC", text.replace("\r\n", "\n").replace("\r", "\n"))
    text = "".join(c for c in text if c in "\n\t" or unicodedata.category(c) not in
                   ("Cc", "Cf", "Co", "Cs", "Zl", "Zp"))
    text = re.sub(r"(?i)/factory", "[factory]", text)
    return text.strip()


MASTER_ISSUE_PREFIX = "Master CI failing at "
TRIAGE_ORDER = ("gemini", "codex", "claude")


class TriageMixin:
    # Discovery ---------------------------------------------------------------------------
    def _is_candidate(self, issue: dict[str, Any]) -> bool:
        labels = {label.get("name") for label in issue.get("labels") or []}
        if "agent:ignore" in labels:
            return False
        if "needs-triage" in labels:
            return True
        if not self.cfg.triage_auto or not self.cfg.triage_since:
            return False
        if labels & set(self.MANAGED_LABELS):
            return False
        created = parse_github_time(issue["created_at"])
        return created >= parse_github_time(self.cfg.triage_since)

    def triage_next(self, unchecked: set[str] = frozenset()) -> bool:
        """Triage at most one issue (pending records first, then newly discovered issues).
        Records whose comments could not be read this tick are skipped."""
        running = getattr(self, "_running_roles", {}).get("triage", 0)
        if self._triage_budget_used() + running >= self.cfg.triage_daily_limit:
            return False
        if self.pick_family("triage", order=TRIAGE_ORDER) is None:
            return False
        busy = self._busy_wos() if hasattr(self, "_busy_wos") else set()
        for listed in self.store.records():
            # Reloaded each time: with parallel VMs another worker may have triaged, or a tick
            # cancelled, this record while this worker's VM job ran without the lock.
            record = self.store.load_record(listed["work_order"])
            if (record is None or record["state"] != "triage" or record["work_order"] in unchecked
                    or record["work_order"] in busy):
                continue
            if self._triage_budget_used() + getattr(self, "_running_roles", {}).get("triage", 0) \
                    >= self.cfg.triage_daily_limit:
                return False
            # A failure is charged to this record (and blocks it after repeated failures); the
            # next candidate then gets its turn instead of the queue stalling.
            if self._guard(record, self.run_triage, record):
                return True
        for issue in self.gh.list_open_issues():
            wo_id = work_order_id(int(issue["number"]))
            if self.store.load_record(wo_id) is not None or not self._is_candidate(issue):
                continue
            record = self.new_record(issue, wo_id)
            if self._guard(record, self.run_triage, record):
                return True
        return False

    def _triage_budget_used(self) -> int:
        state = self.store.load_global()
        today = self.clock.today()
        return sum(1 for entry in state.get("triaged_issues", []) if entry.get("day") == today)

    # Triage ------------------------------------------------------------------------------
    def run_triage(self, record: dict[str, Any]) -> bool:
        pending = record.get("pending_triage")
        if pending:
            # A validated assessment whose publication was interrupted: publish exactly it again
            # instead of asking an agent for a new, possibly different, one.
            self._publish_triage(record, pending["family"], pending["assessment"],
                                 pending.get("specification", ""))
            return True
        family = self.pick_family("triage", order=TRIAGE_ORDER)
        if family is None:
            return False
        issue = self.gh.get_issue(record["issue"])
        if issue.get("state") != "open" or "pull_request" in issue:
            self.set_state(record, "declined", "issue is closed or is a pull request")
            return True
        comments = [c for c in self.gh.list_issue_comments(record["issue"])
                    if render.MARKER not in (c.get("body") or "")]
        specification = self._trusted_specification(issue, comments)
        self.git.fetch()
        head = self.git.rev(f"origin/{self.cfg.base_branch}")
        bundle = self.cfg.staging_dir / "bundles" / f"{record['work_order'].lower()}-triage.bundle"
        self.git.bundle(self.cfg.base_branch, head, bundle)
        # Count the attempt only now: outages while preparing never use up a retry.
        if not self.bump_attempt(record, "triage"):
            return True
        adapter = adapter_for(self.cfg.family(family))
        env, files = self.credentials_for(family)
        timeout = self.cfg.timeouts.triage
        request = RunRequest(
            run_id=self.run_id(record, "triage"), role="triage", family=family,
            head_sha=head, base_sha=head, bundle=bundle,
            files=triage_inputs(issue, comments, self._triage_context(bool(specification)),
                                file_tools_only=family == "gemini"),
            profile=f"llm-{family}-only", timeout=timeout,
            command=adapter.command("triage", timeout), secret_env=env, credential_files=files)
        result = self.execute(record, request)
        state = self.store.load_global()
        state.setdefault("triaged_issues", []).append({"day": self.clock.today(),
                                                       "work_order": record["work_order"]})
        state["triaged_issues"] = state["triaged_issues"][-500:]
        self.store.save_global(state)
        if self.refund_if_not_agent_fault(record, "triage", result.status):
            return True
        if result.status != "ok":
            self.audit.event("triage_failed", work_order=record["work_order"], status=result.status,
                             detail=result.detail[:300])
            return True
        text = result.outputs.get("agent-output.txt", b"").decode("utf-8", "replace")
        assessment = adapter.parse(text)
        if isinstance(assessment, dict) and isinstance(assessment.get("work_order"), dict):
            assessment["work_order"].setdefault("allow_binary_extensions", [])
        try:
            assessment = validate_schema("triage", assessment)
        except SchemaError as error:
            self.audit.event("agent_output_invalid", work_order=record["work_order"], role="triage",
                             error=str(error))
            return True
        if self.leaks(text, assessment):
            self.block(record, "triage output looked like it contained a secret; not published")
            return True
        record["attempts"]["triage"] = 0
        record["triage"] = {"family": family, "recommendation": assessment["recommendation"]}
        record["pending_triage"] = {"family": family, "assessment": assessment,
                                    "specification": specification}
        self.store.save_record(record)
        self._publish_triage(record, family, assessment, specification)
        return True

    def _triage_context(self, maintainer_specification: bool = False) -> str:
        context = ("Factory-protected paths that a work order can never include: "
                   + ", ".join(self.cfg.policy.forbidden_prefixes + self.cfg.policy.forbidden_names))
        if maintainer_specification:
            context += ("\n\nThis issue was written by the maintainer and nobody else has commented. "
                        "Its text is the specification and will be attached to the work order "
                        "unchanged. Recommend implement unless it is unclear or unsafe, keep the "
                        "objective, scope and acceptance criteria faithful to it, and scope "
                        "allowed_paths to the project folders and files it needs.")
        return context

    def _trusted_specification(self, issue: dict[str, Any], comments: list[dict[str, Any]]) -> str:
        """The issue text when only allowlisted maintainers wrote the issue and every comment
        (factory comments excluded); otherwise empty, and the issue stays untrusted input."""
        def maintainer(user: dict[str, Any] | None) -> bool:
            user = user or {}
            return user.get("type") == "User" and user.get("id") in self.cfg.maintainer_ids

        if not maintainer(issue.get("user")) or not all(maintainer(c.get("user")) for c in comments):
            return ""
        text = f"# {issue.get('title') or ''}\n\n{issue.get('body') or ''}"
        return specification_text(text)

    def _assessment_text(self, family: str, a: dict[str, Any]) -> str:
        """Readable summary; every agent-written value is escaped (no links, mentions, HTML)."""
        p = render.plain
        summary = (f"**Triage by {family}:** {p(a['recommendation'], 20)}. {p(a['rationale'], 1500)}\n\n"
                   f"Complexity {p(a['complexity'], 20)} · regression risk "
                   f"{p(a['regression_risk'], 20)} · reproducibility {p(a['reproducibility'], 30)} · "
                   f"product alignment {p(a['product_alignment'], 20)}")
        if a["questions"]:
            summary += "\n\n**Questions**\n" + render.bullets(a["questions"])
        more = [f"**Problem:** {p(a['problem'], 1500)}",
                f"**User value:** {p(a['user_value'], 800)}",
                "**Affected components:** "
                + (", ".join(p(c, 200) for c in a["affected_components"]) or "none"),
                "**Possible duplicates:** "
                + (", ".join(f"#{int(n)}" for n in a["duplicates"]) or "none")]
        return summary + "\n\n" + render.details("Assessment details (AI-generated)", "\n\n".join(more))

    def _publish_triage(self, record: dict[str, Any], family: str, a: dict[str, Any],
                        specification: str = "") -> None:
        # Cleared in memory; the state change below saves it, so an interrupted publication
        # leaves the pending assessment on disk for the next attempt.
        record.pop("pending_triage", None)
        text = self._assessment_text(family, a)
        recommendation = a["recommendation"]
        if recommendation == "needs_info":
            self.post(record["issue"], text, "More information is needed before a work order can "
                      "be proposed. A maintainer can restart triage with "
                      f"`/factory retriage {record['work_order']}`.")
            self.set_state(record, "needs_info", "triage asked for more information")
            return
        if recommendation in ("reject", "duplicate"):
            self.post(record["issue"], text, "The factory does not propose work for this issue. "
                      "The maintainer decides whether to close it.")
            self.set_state(record, "declined", f"triage recommended {recommendation}")
            return
        proposal = dict(a["work_order"])
        proposal["work_order"] = record["work_order"]
        proposal["source_issue"] = record["issue"]
        proposal["revision"] = self.next_revision(record)
        if specification:
            proposal["specification"] = specification
        constraints = list(DEFAULT_CONSTRAINTS)
        for item in proposal.get("constraints") or []:
            if item not in constraints:
                constraints.append(item)
        proposal["constraints"] = constraints[:20]
        # Agent text may mention paths such as docs/factory; a command look-alike is neutralized
        # here so the proposal is not declined for it.
        for key in ("title", "objective", "scope", "acceptance_criteria", "constraints",
                    "human_verification"):
            value = proposal.get(key)
            if isinstance(value, str):
                proposal[key] = re.sub(r"(?i)/factory", "[factory]", value)
            elif isinstance(value, list):
                proposal[key] = [re.sub(r"(?i)/factory", "[factory]", v) if isinstance(v, str) else v
                                 for v in value]
        try:
            self.present_work_order(record, proposal, f"triage by {family}", text)
        except WorkOrderError as error:
            self.post(record["issue"], text, "The proposed work order did not pass the factory "
                      "policy and was not presented for approval:",
                      render.fence("\n".join(error.problems), 6000))
            self.set_state(record, "declined", "proposed work order failed validation")

    # Master health -----------------------------------------------------------------------
    def check_master(self) -> bool:
        now = self.clock.now()
        if self._last_master_check and now - self._last_master_check < dt.timedelta(minutes=10):
            return False
        self._last_master_check = now
        run = self.gh.latest_completed_run(self.cfg.master_workflow, self.cfg.base_branch)
        if not run or run.get("conclusion") not in ("failure", "timed_out", "startup_failure"):
            return False
        sha = str(run.get("head_sha") or "")
        state = self.store.load_global()
        if sha in state["master_failures_seen"]:
            return False
        own = state.get("master_issue")
        if own:
            open_numbers = {int(i["number"]) for i in self.gh.list_open_issues()}
            if own in open_numbers:  # the factory's own tracking issue is still open
                state["master_failures_seen"] = (state["master_failures_seen"] + [sha])[-200:]
                self.store.save_global(state)
                return False
        jobs = self.gh.run_jobs(int(run["id"]))
        failed = []
        for job in jobs:
            if job.get("conclusion") in ("failure", "timed_out", "cancelled"):
                steps = [s.get("name", "") for s in job.get("steps") or []
                         if s.get("conclusion") == "failure"]
                failed.append(f"{job.get('name')}: {job.get('conclusion')}"
                              + (f" (steps: {', '.join(steps)})" if steps else ""))
        body = render.comment(
            f"The latest completed `{self.cfg.master_workflow}` run on `{self.cfg.base_branch}` "
            f"failed at commit `{sha}`.",
            render.fence("\n".join(failed) or "no failed job details", 6000),
            "The factory will triage this like any issue. No repair starts without an approved "
            "work order.")
        issue = self.gh.create_issue(f"{MASTER_ISSUE_PREFIX}{sha[:7]}", self.safe_body(body),
                                     ["needs-triage"])
        state["master_failures_seen"] = (state["master_failures_seen"] + [sha])[-200:]
        if issue and isinstance(issue.get("number"), int) and issue["number"] > 0:
            state["master_issue"] = issue["number"]
        self.store.save_global(state)
        self.audit.event("master_ci_failure", sha=sha, issue=(issue or {}).get("number"))
        return True
