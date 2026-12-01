"""Factory configuration: strict TOML loading with explicit defaults.

Unknown keys are errors, so a typo can never silently disable a control.
"""

from __future__ import annotations

import dataclasses
import re
import tomllib
from pathlib import Path
from typing import Any

FAMILIES = ("claude", "codex", "gemini")
ROLES = ("develop", "review", "triage")

DEFAULT_FORBIDDEN_PREFIXES = (
    "factory/",
    "docs/factory/",
    ".github/",
    ".claude/",
    ".codex/",
    ".gemini/",
    ".agents/",
    ".vscode/",
    ".idea/",
    "scripts/",
    "deploy/",
)
DEFAULT_FORBIDDEN_NAMES = (
    "agents.md",
    "claude.md",
    "gemini.md",
    "global.json",
    "directory.build.props",
    "directory.build.targets",
    "directory.packages.props",
    "nuget.config",
    "security.md",
    "codeowners",
    "skills-lock.json",
    ".mcp.json",
    "mcp.json",
    ".cursorrules",
    ".aider.conf.yml",
)
DEFAULT_SENSITIVE_GLOBS = (
    # Timing calculations, race rules, device input, persistence, migrations and audit history
    # need an explicit work order scope, risk_level high and every eligible reviewer.
    "src/openskitime.timing/*",
    "src/openskitime.domain/*",
    "src/openskitime.persistence/*",
    "src/openskitime.devices/*",
    "src/openskitime.timyusbhost/*",
    "src/openskitime.recognition/*",
    "src/openskitime.application/*stream*",
    "src/openskitime.application/*decoder*",
    "src/openskitime.application/*capture*",
    "src/openskitime.application/*time*",
    "src/openskitime.application/*timing*",
    "src/openskitime.application/*clock*",
    "src/openskitime.application/*fis*",
    "src/openskitime.application/*result*",
    "src/openskitime.application/*audit*",
    "src/openskitime.application/*migration*",
)
DEFAULT_REQUIRED_CHECKS = (
    "Secrets",
    "Website",
    "Windows tests",
    "Infrastructure",
    "Windows security",
    "Container security",
)
DEFAULT_PROVIDER_HOSTS = {
    "claude": ("api.anthropic.com",),
    "codex": ("api.openai.com", "chatgpt.com", "auth.openai.com"),
    "gemini": ("daily-cloudcode-pa.googleapis.com", "cloudcode-pa.googleapis.com",
               "oauth2.googleapis.com", "www.googleapis.com"),
}
DEFAULT_NUGET_HOSTS = ("api.nuget.org", "globalcdn.nuget.org")


class ConfigError(ValueError):
    pass


@dataclasses.dataclass(frozen=True)
class FamilyConfig:
    name: str
    enabled: bool = False
    roles: tuple[str, ...] = ("review", "triage")
    model: str = ""
    effort: str = ""
    daily_runs: int = 12
    daily_minutes: int = 360
    cooldown_minutes: int = 60
    # Paths under the guest agent profile copied in before and back after each run.
    credential_files: tuple[str, ...] = ()
    # Name of the DPAPI-protected secret passed as an environment variable, if any.
    token_secret: str = ""
    token_env: str = ""
    # Extra arguments for the develop role, set only after `factory doctor --providers`.
    develop_args: tuple[str, ...] = ()


@dataclasses.dataclass(frozen=True)
class VmConfig:
    name: str = "ostf-agent"
    checkpoint: str = "clean"
    switch: str = "ostf-internal"
    host_ip: str = "172.31.250.1"
    vm_ip: str = "172.31.250.10"
    proxy_port: int = 8443
    boot_timeout_seconds: int = 300
    # Parallel VMs: one name and one internal address per VM (the first pair replaces
    # name/vm_ip). Empty lists mean the single VM above.
    names: tuple[str, ...] = ()
    vm_ips: tuple[str, ...] = ()
    # Local hour (0-23) for the nightly golden refresh: every VM's 'clean' checkpoint gets the
    # latest master branch, restored and built, so verification builds are incremental.
    # 24 turns the refresh off.
    refresh_hour: int = 24

    @property
    def pool(self) -> tuple[tuple[str, str], ...]:
        """(name, address) of every VM the factory may run jobs in."""
        if not self.names:
            return ((self.name, self.vm_ip),)
        return tuple(zip(self.names, self.vm_ips))


@dataclasses.dataclass(frozen=True)
class PolicyConfig:
    forbidden_prefixes: tuple[str, ...] = DEFAULT_FORBIDDEN_PREFIXES
    forbidden_names: tuple[str, ...] = DEFAULT_FORBIDDEN_NAMES
    sensitive_globs: tuple[str, ...] = DEFAULT_SENSITIVE_GLOBS
    max_files: int = 60
    max_patch_bytes: int = 600_000
    max_added_lines: int = 6_000
    binary_extensions: tuple[str, ...] = ()
    allowed_email_domains: tuple[str, ...] = (
        "example.com",
        "example.org",
        "example.net",
        "example.invalid",
        "users.noreply.github.com",
        "noreply.github.com",
        "anthropic.com",
        "openai.com",
        "google.com",
    )
    desktop_e2e_prefixes: tuple[str, ...] = ("src/openskitime.desktop/",)


@dataclasses.dataclass(frozen=True)
class Timeouts:
    develop: int = 3600
    verify: int = 2400
    e2e: int = 3600
    review: int = 1500
    triage: int = 900
    ci_hours: int = 6


@dataclasses.dataclass(frozen=True)
class Config:
    repo: str
    maintainer_ids: tuple[int, ...]
    home: Path
    git_author_name: str
    git_author_email: str
    base_branch: str = "master"
    poll_seconds: int = 120
    families: dict[str, FamilyConfig] = dataclasses.field(default_factory=dict)
    reviewers: tuple[str, ...] = ("codex", "gemini")
    required_checks: tuple[str, ...] = DEFAULT_REQUIRED_CHECKS
    master_workflow: str = "ci.yml"
    max_review_iterations: int = 2
    max_attempts: int = 2
    max_verify_failures: int = 2
    daily_runs_total: int = 30
    triage_auto: bool = False
    triage_since: str = ""
    triage_daily_limit: int = 6
    timeouts: Timeouts = Timeouts()
    vm: VmConfig = VmConfig()
    policy: PolicyConfig = PolicyConfig()
    provider_hosts: dict[str, tuple[str, ...]] = dataclasses.field(
        default_factory=lambda: dict(DEFAULT_PROVIDER_HOSTS)
    )
    nuget_hosts: tuple[str, ...] = DEFAULT_NUGET_HOSTS

    @property
    def owner(self) -> str:
        return self.repo.split("/", 1)[0]

    @property
    def state_dir(self) -> Path:
        return self.home / "state"

    @property
    def publish_dir(self) -> Path:
        return self.home / "publish" / self.repo.split("/", 1)[1]

    @property
    def staging_dir(self) -> Path:
        return self.home / "staging"

    def family(self, name: str) -> FamilyConfig:
        return self.families.get(name, FamilyConfig(name=name))

    def proxy_profiles(self) -> dict[str, tuple[str, ...]]:
        profiles: dict[str, tuple[str, ...]] = {"none": (), "restore": self.nuget_hosts}
        for family in FAMILIES:
            hosts = self.provider_hosts.get(family, ())
            profiles[f"llm-{family}"] = tuple(hosts) + tuple(self.nuget_hosts)
            profiles[f"llm-{family}-only"] = tuple(hosts)
        return profiles


_REPO_RE = re.compile(r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")


def _build(cls, data: dict[str, Any], where: str, **extra):
    fields = {f.name: f for f in dataclasses.fields(cls)}
    unknown = set(data) - set(fields)
    if unknown:
        raise ConfigError(f"{where}: unknown keys {sorted(unknown)}")
    values: dict[str, Any] = dict(extra)
    for key, value in data.items():
        default = fields[key].default
        if isinstance(default, tuple) or key in ("roles", "credential_files", "develop_args"):
            if not isinstance(value, list) or not all(isinstance(v, (str, int)) for v in value):
                raise ConfigError(f"{where}.{key}: expected a list")
            value = tuple(value)
        elif isinstance(default, bool):
            if not isinstance(value, bool):
                raise ConfigError(f"{where}.{key}: expected true or false")
        elif isinstance(default, int):
            if not isinstance(value, int) or isinstance(value, bool) or value < 0:
                raise ConfigError(f"{where}.{key}: expected a non-negative integer")
        elif isinstance(default, str):
            if not isinstance(value, str):
                raise ConfigError(f"{where}.{key}: expected a string")
        values[key] = value
    return cls(**values)


def parse_config(data: dict[str, Any]) -> Config:
    allowed = {
        "repo", "maintainer_ids", "home", "git_author_name", "git_author_email", "base_branch",
        "poll_seconds", "reviewers", "required_checks", "master_workflow", "max_review_iterations",
        "max_attempts", "max_verify_failures", "daily_runs_total", "triage", "timeouts", "vm",
        "policy", "families", "provider_hosts", "nuget_hosts",
    }
    unknown = set(data) - allowed
    if unknown:
        raise ConfigError(f"unknown top-level keys {sorted(unknown)}")
    for key in ("repo", "maintainer_ids", "home", "git_author_name", "git_author_email"):
        if key not in data:
            raise ConfigError(f"missing required key '{key}'")
    repo = data["repo"]
    if not isinstance(repo, str) or not _REPO_RE.match(repo):
        raise ConfigError("repo must be 'owner/name'")
    ids = data["maintainer_ids"]
    if (
        not isinstance(ids, list)
        or not ids
        or not all(isinstance(i, int) and not isinstance(i, bool) and i > 0 for i in ids)
    ):
        raise ConfigError("maintainer_ids must be a non-empty list of numeric GitHub user IDs")

    families: dict[str, FamilyConfig] = {}
    for name, fam in (data.get("families") or {}).items():
        if name not in FAMILIES:
            raise ConfigError(f"families.{name}: unknown family (expected one of {FAMILIES})")
        if not isinstance(fam, dict):
            raise ConfigError(f"families.{name}: expected a table")
        built = _build(FamilyConfig, fam, f"families.{name}", name=name)
        bad = set(built.roles) - set(ROLES)
        if bad:
            raise ConfigError(f"families.{name}.roles: unknown roles {sorted(bad)}")
        families[name] = built

    reviewers = tuple(data.get("reviewers", ("codex", "gemini")))
    if not reviewers or any(r not in FAMILIES for r in reviewers):
        raise ConfigError("reviewers must list families")

    triage = data.get("triage") or {}
    unknown = set(triage) - {"auto", "since", "daily_limit"}
    if unknown:
        raise ConfigError(f"triage: unknown keys {sorted(unknown)}")
    since = triage.get("since", "")
    if since and not re.match(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", str(since)):
        raise ConfigError("triage.since must be an ISO UTC timestamp like 2026-12-01T00:00:00Z")

    provider_hosts = dict(DEFAULT_PROVIDER_HOSTS)
    for name, hosts in (data.get("provider_hosts") or {}).items():
        if name not in FAMILIES or not isinstance(hosts, list):
            raise ConfigError(f"provider_hosts.{name}: expected a list for a known family")
        provider_hosts[name] = tuple(str(h).lower() for h in hosts)

    simple: dict[str, Any] = {}
    for key in ("base_branch", "master_workflow"):
        if key in data:
            if not isinstance(data[key], str) or not data[key]:
                raise ConfigError(f"{key}: expected a non-empty string")
            simple[key] = data[key]
    for key in ("poll_seconds", "max_review_iterations", "max_attempts", "max_verify_failures",
                "daily_runs_total"):
        if key in data:
            if not isinstance(data[key], int) or isinstance(data[key], bool) or data[key] < 0:
                raise ConfigError(f"{key}: expected a non-negative integer")
            simple[key] = data[key]
    if "required_checks" in data:
        simple["required_checks"] = tuple(str(c) for c in data["required_checks"])
    if "nuget_hosts" in data:
        simple["nuget_hosts"] = tuple(str(h).lower() for h in data["nuget_hosts"])

    vm = _build(VmConfig, data.get("vm") or {}, "vm")
    if len(vm.names) != len(vm.vm_ips):
        raise ConfigError("vm.names and vm.vm_ips must have the same length")
    if len(set(n.lower() for n in vm.names)) != len(vm.names) or len(set(vm.vm_ips)) != len(vm.vm_ips):
        raise ConfigError("vm.names and vm.vm_ips must not repeat")
    for name in vm.names:
        if not re.match(r"^[A-Za-z0-9][A-Za-z0-9-]{0,62}$", name):
            raise ConfigError(f"vm.names: invalid VM name {name!r}")
    for address in vm.vm_ips:
        if not re.match(r"^\d{1,3}(\.\d{1,3}){3}$", address) or address == vm.host_ip:
            raise ConfigError(f"vm.vm_ips: invalid VM address {address!r}")
    if vm.refresh_hour > 24:
        raise ConfigError("vm.refresh_hour must be 0-23, or 24 to turn the refresh off")

    return Config(
        repo=repo,
        maintainer_ids=tuple(ids),
        home=Path(str(data["home"])),
        git_author_name=str(data["git_author_name"]),
        git_author_email=str(data["git_author_email"]),
        families=families,
        reviewers=reviewers,
        triage_auto=bool(triage.get("auto", False)),
        triage_since=str(since),
        triage_daily_limit=int(triage.get("daily_limit", 6)),
        timeouts=_build(Timeouts, data.get("timeouts") or {}, "timeouts"),
        vm=vm,
        policy=_policy(data.get("policy") or {}),
        provider_hosts=provider_hosts,
        **simple,
    )


def _policy(data: dict[str, Any]) -> PolicyConfig:
    """Extra forbidden entries are added to the defaults; they can never be removed."""
    data = dict(data)
    extra_prefixes = tuple(data.pop("extra_forbidden_prefixes", ()))
    extra_names = tuple(data.pop("extra_forbidden_names", ()))
    for key in ("forbidden_prefixes", "forbidden_names"):
        if key in data:
            raise ConfigError(f"policy.{key} cannot be replaced; use policy.extra_{key}")
    built = _build(PolicyConfig, data, "policy")
    return dataclasses.replace(
        built,
        forbidden_prefixes=DEFAULT_FORBIDDEN_PREFIXES + tuple(p.lower() for p in extra_prefixes),
        forbidden_names=DEFAULT_FORBIDDEN_NAMES + tuple(n.lower() for n in extra_names),
        sensitive_globs=tuple(g.lower() for g in built.sensitive_globs),
        desktop_e2e_prefixes=tuple(p.lower() for p in built.desktop_e2e_prefixes),
    )


def load_config(path: Path) -> Config:
    with open(path, "rb") as handle:
        return parse_config(tomllib.load(handle))
