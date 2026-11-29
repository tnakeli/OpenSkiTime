"""Execution backend interface. The only implementation that runs real agents is the Hyper-V
VM backend; FakeBackend serves tests and dry runs, UnavailableBackend fails closed."""

from __future__ import annotations

import dataclasses
import re
from pathlib import Path
from typing import Callable, Protocol

OUTPUT_NAMES = ("patch.diff", "agent-output.txt", "log.txt", "status.json", "verify.json",
                "probe.json")
OUTPUT_LIMITS = {"patch.diff": 2_000_000, "agent-output.txt": 1_000_000, "log.txt": 200_000,
                 "status.json": 20_000, "verify.json": 50_000, "probe.json": 50_000}
INPUT_NAME = re.compile(r"^[a-z][a-z0-9-]{0,40}\.(md|json|diff|txt)$")
STATUSES = ("ok", "failed", "timeout", "cancelled", "usage_limit", "infra_error")


@dataclasses.dataclass(frozen=True)
class GuestCommand:
    exe: str
    args: tuple[str, ...]
    env: tuple[tuple[str, str], ...] = ()
    output: str = "stdout"  # stdout | file


@dataclasses.dataclass
class RunRequest:
    run_id: str
    role: str  # develop | review | triage | verify | probe | smoke
    family: str | None
    head_sha: str
    base_sha: str
    bundle: Path | None
    files: dict[str, bytes]
    profile: str
    timeout: int
    command: GuestCommand | None = None
    secret_env: dict[str, str] = dataclasses.field(default_factory=dict, repr=False)
    credential_files: dict[str, bytes] = dataclasses.field(default_factory=dict, repr=False)
    phases: tuple[tuple[str, str], ...] = ()  # verify: (phase, proxy profile)
    collect_patch: bool = False

    def __post_init__(self) -> None:
        for name in self.files:
            if not INPUT_NAME.match(name):
                raise ValueError(f"invalid input file name {name!r}")


@dataclasses.dataclass
class RunResult:
    status: str
    outputs: dict[str, bytes] = dataclasses.field(default_factory=dict)
    exit_code: int | None = None
    seconds: float = 0.0
    detail: str = ""
    credential_files: dict[str, bytes] = dataclasses.field(default_factory=dict, repr=False)


CancelCheck = Callable[[], bool]
ProfileSetter = Callable[[str], None]


class ExecutionBackend(Protocol):
    name: str

    def available(self) -> tuple[bool, str]: ...

    def run(self, request: RunRequest, cancel: CancelCheck, set_profile: ProfileSetter) -> RunResult: ...

    def reset(self) -> None: ...


class UnavailableBackend:
    name = "unavailable"

    def __init__(self, reason: str):
        self.reason = reason

    def available(self) -> tuple[bool, str]:
        return False, self.reason

    def run(self, request, cancel, set_profile) -> RunResult:
        return RunResult("infra_error", detail=self.reason)

    def reset(self) -> None:
        pass


class FakeBackend:
    """Scripted backend. `script` maps a role or (role, family) to a callable or RunResult."""

    name = "fake"

    def __init__(self, script: dict | None = None):
        self.script = dict(script or {})
        self.requests: list[RunRequest] = []
        self.resets = 0
        self.profiles: list[str] = []

    def available(self) -> tuple[bool, str]:
        return True, "fake backend"

    def run(self, request: RunRequest, cancel: CancelCheck, set_profile: ProfileSetter) -> RunResult:
        self.requests.append(request)
        set_profile(request.profile)
        self.profiles.append(request.profile)
        for phase, profile in request.phases:
            set_profile(profile)
            self.profiles.append(profile)
        handler = self.script.get((request.role, request.family), self.script.get(request.role))
        if handler is None:
            return RunResult("failed", detail=f"no scripted result for {request.role}")
        if cancel():
            return RunResult("cancelled", detail="cancelled")
        result = handler(request) if callable(handler) else handler
        set_profile("none")
        return result

    def reset(self) -> None:
        self.resets += 1
