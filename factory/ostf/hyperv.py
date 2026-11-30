"""Hyper-V VM execution backend (host side).

All Hyper-V work happens in the trusted PowerShell script vm/Invoke-OstfJob.ps1. The job,
including guest passwords and provider credentials, travels on stdin, never in argv. Outputs
come back into a staging folder and are read here as size-limited data.
"""

from __future__ import annotations

import base64
import json
import os
import queue
import secrets as _secrets
import shutil
import stat
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Callable

from .backend import OUTPUT_LIMITS, OUTPUT_NAMES, RunRequest, RunResult
from .config import Config
from .secrets import SecretStore

RESULT_PREFIX = "OSTF-RESULT "
PHASE_PREFIX = "OSTF-PHASE "
_REPARSE = 0x400


def _result_line(line: str, nonce: str) -> dict[str, Any] | None:
    prefix = f"{RESULT_PREFIX}{nonce} "
    if not line.startswith(prefix):
        return None
    try:
        value = json.loads(line[len(prefix):])
    except ValueError:
        return None
    return value if isinstance(value, dict) else None


def is_plain_file(path: Path) -> bool:
    info = os.lstat(path)
    if stat.S_ISLNK(info.st_mode) or not stat.S_ISREG(info.st_mode):
        return False
    return not (getattr(info, "st_file_attributes", 0) & _REPARSE)


def collect_outputs(out_dir: Path) -> tuple[dict[str, bytes], list[str]]:
    outputs: dict[str, bytes] = {}
    problems: list[str] = []
    if not out_dir.is_dir():
        return outputs, ["no output folder"]
    for entry in sorted(out_dir.iterdir()):
        if entry.name == "cred":
            continue
        if entry.name not in OUTPUT_NAMES:
            problems.append(f"unexpected output {entry.name!r} ignored")
            continue
        if not is_plain_file(entry):
            problems.append(f"output {entry.name} is not a plain file")
            continue
        size = entry.stat().st_size
        if size > OUTPUT_LIMITS[entry.name]:
            problems.append(f"output {entry.name} is {size} bytes (limit {OUTPUT_LIMITS[entry.name]})")
            continue
        outputs[entry.name] = entry.read_bytes()
    return outputs, problems


class HyperVBackend:
    name = "hyperv"

    def __init__(self, config: Config, secrets: SecretStore, script: Path,
                 audit: Callable[..., Any], popen: Callable[..., Any] = subprocess.Popen,
                 monotonic: Callable[[], float] = time.monotonic):
        self.config = config
        self.secrets = secrets
        self.script = script
        self.audit = audit
        self._popen = popen
        self._monotonic = monotonic
        self._available: tuple[float, tuple[bool, str]] | None = None
        self.pool = config.vm.pool
        # Slots (indexes into the pool) whose VM passed the last host check.
        self.ready_slots: list[int] = []

    @property
    def slots(self) -> int:
        return len(self.pool)

    def address(self, slot: int) -> str:
        return self.pool[slot][1]

    # Job transport ---------------------------------------------------------------------
    def _vm(self, slot: int = 0) -> dict[str, Any]:
        vm = self.config.vm
        name, address = self.pool[slot]
        return {"name": name, "checkpoint": vm.checkpoint, "switch": vm.switch,
                "host_ip": vm.host_ip, "vm_ip": address, "proxy_port": vm.proxy_port,
                "boot_timeout": vm.boot_timeout_seconds, "isolated": len(self.pool) > 1}

    def _guest_credentials(self) -> dict[str, str]:
        admin = self.secrets.get_text("guest_admin_password")
        agent = self.secrets.get_text("guest_agent_password")
        if not admin or not agent:
            raise RuntimeError("guest passwords are not configured (factory secrets set ...)")
        return {"admin_password": admin, "agent_password": agent}

    def _start(self, job: dict[str, Any]):
        """Start the trusted host script. Control lines carry a random per-job nonce that only
        the host script knows (the guest never sees the job), so text a guest process manages to
        print cannot impersonate a phase request or a result."""
        job = dict(job, nonce=_secrets.token_hex(16))
        command = ["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy",
                   "Bypass", "-File", str(self.script)]
        proc = self._popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                           stderr=subprocess.STDOUT, text=True, encoding="utf-8", bufsize=1)
        proc.stdin.write(json.dumps(job) + "\n")
        proc.stdin.flush()
        lines: queue.Queue[str | None] = queue.Queue()

        def pump() -> None:
            for line in proc.stdout:
                lines.put(line.rstrip("\r\n"))
            lines.put(None)

        threading.Thread(target=pump, daemon=True).start()
        return proc, lines, job["nonce"]

    def _simple(self, job: dict[str, Any], timeout: int) -> dict[str, Any] | None:
        proc, lines, nonce = self._start(job)
        deadline = self._monotonic() + timeout
        result = None
        while self._monotonic() < deadline:
            try:
                line = lines.get(timeout=1)
            except queue.Empty:
                continue
            if line is None:
                break
            parsed = _result_line(line, nonce)
            if parsed is not None:
                result = parsed
        else:
            proc.kill()
        proc.wait(timeout=30)
        return result

    # Backend API -------------------------------------------------------------------------
    def _check_slot(self, slot: int) -> tuple[bool, str]:
        try:
            result = self._simple({"action": "test-host", "vm": self._vm(slot)}, 180)
        except (OSError, ValueError) as error:
            return False, f"cannot run the Hyper-V host check: {error}"
        checks = (result or {}).get("checks") or []
        failed = [c for c in checks if not c.get("ok")]
        if not checks:
            return False, "the Hyper-V host check returned no result"
        if failed:
            return False, "; ".join(f"{c.get('name')}: {c.get('detail')}" for c in failed)
        return True, "ready"

    def available(self) -> tuple[bool, str]:
        """Ready when at least one VM passes its host check; the others are left out."""
        now = self._monotonic()
        if self._available and now - self._available[0] < 600:
            return self._available[1]
        ready, problems = [], []
        for slot, (name, _address) in enumerate(self.pool):
            ok, reason = self._check_slot(slot)
            if ok:
                ready.append(slot)
            else:
                problems.append(f"{name}: {reason}" if len(self.pool) > 1 else reason)
        self.ready_slots = ready
        if not ready:
            verdict = (False, "; ".join(problems))
        elif problems:
            self.audit("vm_unavailable", problems=problems)
            verdict = (True, f"{len(ready)} of {len(self.pool)} Hyper-V VMs ready")
        else:
            verdict = (True, "Hyper-V VM ready" if len(self.pool) == 1
                       else f"{len(ready)} Hyper-V VMs ready")
        self._available = (now, verdict)
        return verdict

    def host_checks(self) -> list[dict[str, Any]]:
        checks = []
        for slot, (name, _address) in enumerate(self.pool):
            result = self._simple({"action": "test-host", "vm": self._vm(slot)}, 180)
            for check in (result or {}).get("checks") or []:
                if len(self.pool) > 1:
                    check = dict(check, name=f"{name}: {check.get('name')}")
                checks.append(check)
        return checks

    def reset(self, slot: int | None = None) -> None:
        for index in range(len(self.pool)) if slot is None else (slot,):
            self._simple({"action": "reset", "vm": self._vm(index)},
                         self.config.vm.boot_timeout_seconds + 120)

    def run(self, request: RunRequest, cancel: Callable[[], bool],
            set_profile: Callable[[str], None], slot: int = 0) -> RunResult:
        stage = self.config.staging_dir / request.run_id
        try:
            return self._run_staged(request, cancel, set_profile, stage, slot)
        finally:
            # Whatever happened (including a failure to start PowerShell), the proxy is closed
            # and the transfer folder, which held credentials, is removed.
            set_profile("none")
            shutil.rmtree(stage, ignore_errors=True)

    def _run_staged(self, request: RunRequest, cancel: Callable[[], bool],
                    set_profile: Callable[[str], None], stage: Path, slot: int = 0) -> RunResult:
        if stage.exists():
            shutil.rmtree(stage)
        in_dir, out_dir = stage / "in", stage / "out"
        in_dir.mkdir(parents=True)
        out_dir.mkdir()
        for name, data in request.files.items():
            (in_dir / name).write_bytes(data)
        if request.bundle:
            shutil.copyfile(request.bundle, in_dir / "repo.bundle")
        job = {
            "action": "run",
            "vm": self._vm(slot),
            "run_id": request.run_id,
            "role": request.role,
            "family": request.family or "",
            "head_sha": request.head_sha,
            "base_sha": request.base_sha,
            "in_dir": str(in_dir),
            "out_dir": str(out_dir),
            "timeout": request.timeout,
            "collect_patch": request.collect_patch,
            "phases": [p for p, _ in request.phases],
            "command": None if request.command is None else {
                "exe": request.command.exe, "args": list(request.command.args),
                "env": dict(request.command.env), "output": request.command.output},
            "guest": self._guest_credentials(),
            "secret_env": request.secret_env,
            "credential_files": {k: base64.b64encode(v).decode() for k, v in
                                 request.credential_files.items()},
        }
        phase_profiles = dict(request.phases)
        started = self._monotonic()
        deadline = started + request.timeout + 2 * self.config.vm.boot_timeout_seconds + 600
        expected_phases = [p for p, _ in request.phases]
        status, detail, summary = "infra_error", "the VM job ended without a result", None
        last_cancel_check = 0.0
        log_tail: list[str] = []
        proc = None
        try:
            set_profile(request.profile)
            proc, lines, nonce = self._start(job)
            while True:
                now = self._monotonic()
                if now > deadline:
                    status, detail = "timeout", "the VM job exceeded its deadline"
                    break
                if now - last_cancel_check > 15:
                    last_cancel_check = now
                    if cancel():
                        status, detail = "cancelled", "cancelled by the orchestrator"
                        break
                try:
                    line = lines.get(timeout=2)
                except queue.Empty:
                    continue
                if line is None:
                    break
                phase_prefix = f"{PHASE_PREFIX}{nonce} "
                if line.startswith(phase_prefix):
                    phase = line[len(phase_prefix):].strip()
                    # Phases are answered only in the declared order, never repeated.
                    if expected_phases and phase == expected_phases[0]:
                        expected_phases.pop(0)
                        set_profile(phase_profiles.get(phase, "none"))
                        proc.stdin.write("continue\n")
                        proc.stdin.flush()
                    continue
                parsed = _result_line(line, nonce)
                if parsed is not None:
                    summary = parsed
                else:
                    log_tail = (log_tail + [line[:300]])[-40:]
            if summary is not None and status == "infra_error":
                status = str(summary.get("status", "infra_error"))
                detail = str(summary.get("detail", ""))[:2000]
        finally:
            set_profile("none")
            if proc is not None and proc.poll() is None:
                proc.kill()
                proc.wait(timeout=30)
                try:
                    self.reset(slot)
                except Exception as error:  # noqa: BLE001 - reported, the next run resets again
                    self.audit("vm_reset_failed", error=str(error))
        if status not in ("ok", "failed", "timeout", "cancelled", "usage_limit", "infra_error"):
            status = "infra_error"
        outputs, problems = collect_outputs(out_dir)
        credentials: dict[str, bytes] = {}
        cred_map = (summary or {}).get("credentials") or {}
        for index, relative in cred_map.items():
            path = out_dir / "cred" / f"cred-{int(index)}"
            if relative in request.credential_files and path.exists() and is_plain_file(path):
                if path.stat().st_size <= 100_000:
                    credentials[relative] = path.read_bytes()
        if problems:
            detail = (detail + "; " + "; ".join(problems)).strip("; ")
        if status == "infra_error" and log_tail:
            detail = detail + " | " + " / ".join(log_tail[-5:])
        exit_code = (summary or {}).get("exit_code")
        return RunResult(status, outputs, exit_code if isinstance(exit_code, int) else None,
                         self._monotonic() - started, detail, credentials)

    def probe(self, profile_hosts: list[str], set_profile: Callable[[str], None],
              slot: int = 0) -> dict[str, Any]:
        """Isolation probes inside the VM (doctor --isolation)."""
        set_profile("probe")
        try:
            result = self._simple({
                "action": "probe", "vm": self._vm(slot), "guest": self._guest_credentials(),
                "allowed_host": profile_hosts[0] if profile_hosts else "",
            }, self.config.vm.boot_timeout_seconds * 2 + 600)
        finally:
            set_profile("none")
        return result or {"checks": [{"name": "probe", "ok": False, "detail": "no result"}]}
