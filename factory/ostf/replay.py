"""Replay one pipeline step of a work order in the VM, for diagnosing the factory.

A replay builds exactly the VM job the pipeline would build, runs it, and saves the outputs for
the maintainer. It never changes the work order's record, state, attempts, branch or pull
request, and posts nothing to GitHub. Provider budgets and cooldowns still apply to agent runs,
because they spend the provider's real quota.
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

from .agents import adapter_for
from .schemas import SchemaError, validate as validate_schema

STEPS = ("verify", "review")


class ReplayError(Exception):
    pass


def replay(orch, work_order_id: str, step: str, family: str | None = None,
           patch: bytes | None = None, e2e: bool | None = None) -> dict[str, Any]:
    """Run `step` for `work_order_id` and return a summary; outputs go to the staging folder."""
    from .pipeline import _findings_text, _verify_summary, known_e2e_failure, normalize_findings

    if step not in STEPS:
        raise ReplayError(f"unknown step {step!r}; use one of {', '.join(STEPS)}")
    record = orch.store.load_record(work_order_id)
    if record is None or not record.get("task"):
        raise ReplayError(f"{work_order_id} has no task to replay (it was never started)")
    work_order = orch._work_order(record)
    if work_order is None:
        raise ReplayError(f"{work_order_id}: the approved work order could not be loaded")
    task = record["task"]
    orch.git.fetch()
    stamp = orch.clock.now().strftime("%Y%m%dT%H%M%S")
    run_id = f"replay-{work_order_id.lower()}-{step}-{stamp}"

    if step == "verify":
        if patch is None and task.get("pending_patch"):
            head = task["head_sha"]
            patch = orch.store.artifact_path(work_order_id, task["pending_patch"]).read_bytes()
        elif patch is None:
            # Published already: the branch's whole change, applied to its base.
            head = task["base_sha"]
            patch = orch.git.git("diff", "--binary", "--no-color", "--no-ext-diff", "--no-textconv",
                                 "--no-renames", f"{task['base_sha']}...{task['head_sha']}").encode()
        else:
            head = task["head_sha"]
        if not patch.strip():
            raise ReplayError("the patch to verify is empty")
        request = orch.verify_request(record, run_id, head, patch, e2e)
    else:
        if task["head_sha"] == task["base_sha"]:
            raise ReplayError(f"{work_order_id} has no published commit to review")
        family = family or next(iter(task.get("reviewers") or []), None)
        if not family:
            raise ReplayError("name the reviewer with --family")
        if family in set(task.get("contributors") or []) | {task.get("developer")}:
            raise ReplayError(f"{family} contributed code to {work_order_id} and cannot review it")
        changed = [path for _status, path in orch.git.changed_files(task["base_sha"], task["head_sha"])]
        request = orch.review_request(record, work_order, run_id, family, changed)

    orch.audit.event("replay_start", work_order=work_order_id, step=step, run_id=run_id,
                     family=request.family)
    result = orch.execute(None, request)
    out = Path(orch.cfg.staging_dir) / "replay" / run_id
    out.mkdir(parents=True, exist_ok=True)
    for name, data in result.outputs.items():
        if "/" not in name and "\\" not in name:
            (out / name).write_bytes(data)
    summary: dict[str, Any] = {"run_id": run_id, "work_order": work_order_id, "step": step,
                               "status": result.status, "exit_code": result.exit_code,
                               "seconds": round(result.seconds), "detail": result.detail[:500],
                               "outputs": str(out)}
    if step == "verify":
        summary["verification"] = _verify_summary(result.outputs.get("verify.json", b""),
                                                  known_e2e_failure=known_e2e_failure(task))
    elif result.status == "ok":
        text = result.outputs.get("agent-output.txt", b"").decode("utf-8", "replace")
        try:
            review = validate_schema("review", adapter_for(orch.cfg.family(request.family)).parse(text))
            findings = normalize_findings(review["findings"], changed)
            summary["verdict"] = review["verdict"]
            summary["review"] = _findings_text(review["summary"], findings)
        except (SchemaError, KeyError, ValueError) as error:
            summary["review_error"] = str(error)
    (out / "replay.json").write_text(json.dumps(summary, indent=2, default=str), encoding="utf-8")
    orch.audit.event("replay_end", work_order=work_order_id, step=step, run_id=run_id,
                     status=result.status)
    return summary
