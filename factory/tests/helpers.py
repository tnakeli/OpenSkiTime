"""Test fakes: an in-memory GitHub, a scripted backend and a real local git remote."""

from __future__ import annotations

import datetime as dt
import json
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from ostf.audit import Audit  # noqa: E402
from ostf.backend import FakeBackend, RunResult  # noqa: E402
from ostf.clock import FixedClock, iso  # noqa: E402
from ostf.config import parse_config  # noqa: E402
from ostf.github import MUTATION_METHODS, READ_METHODS  # noqa: E402
from ostf.gitops import Git  # noqa: E402
from ostf.orchestrator import Orchestrator  # noqa: E402
from ostf.redact import SecretMatcher  # noqa: E402
from ostf.state import Store  # noqa: E402

MAINTAINER = 4242
OUTSIDER = 777
START = dt.datetime(2026, 12, 1, 8, 0, 0, tzinfo=dt.timezone.utc)


def make_config(home: Path, **overrides: Any):
    data = {
        "repo": "example/OpenSkiTime",
        "maintainer_ids": [MAINTAINER],
        "home": str(home),
        "git_author_name": "Factory Test",
        "git_author_email": "factory@example.invalid",
        "required_checks": ["Windows tests", "Secrets"],
        "families": {
            "claude": {"enabled": True, "roles": ["develop", "triage"]},
            "codex": {"enabled": True, "roles": ["develop", "review", "triage"]},
            "gemini": {"enabled": True, "roles": ["review", "triage"]},
        },
    }
    data.update(overrides)
    return parse_config(data)


class FakeGitHub:
    def __init__(self, clock: FixedClock):
        self.clock = clock
        self.issues: dict[int, dict[str, Any]] = {}
        self.comments: dict[int, list[dict[str, Any]]] = {}
        self.pulls: dict[int, dict[str, Any]] = {}
        self.checks: dict[str, list[dict[str, Any]]] = {}
        self.labels: dict[int, set[str]] = {}
        self.master_run: dict[str, Any] | None = None
        self.ready: list[str] = []
        self.calls: list[str] = []
        self._next_id = 1000
        self._next_number = 500

    def _id(self) -> int:
        self._next_id += 1
        return self._next_id

    # Test helpers ------------------------------------------------------------------------
    def add_issue(self, number: int, title: str, body: str, labels=(),
                  author: int = OUTSIDER) -> dict[str, Any]:
        issue = {"number": number, "title": title, "body": body, "state": "open",
                 "labels": [{"name": n} for n in labels], "created_at": iso(self.clock.now()),
                 "author_association": "OWNER" if author == MAINTAINER else "NONE",
                 "user": {"id": author, "login": "someone", "type": "User"}}
        self.issues[number] = issue
        self.labels[number] = set(labels)
        self.comments.setdefault(number, [])
        return issue

    def user_comment(self, number: int, body: str, user_id: int = MAINTAINER, user_type: str = "User",
                     login: str = "maintainer", edited: bool = False) -> dict[str, Any]:
        now = iso(self.clock.now())
        later = iso(self.clock.now() + dt.timedelta(seconds=30))
        comment = {"id": self._id(), "body": body, "created_at": now,
                   "updated_at": later if edited else now,
                   "user": {"id": user_id, "login": login, "type": user_type}}
        self.comments.setdefault(number, []).append(comment)
        return comment

    def factory_comments(self, number: int) -> list[str]:
        return [c["body"] for c in self.comments.get(number, []) if c["user"]["login"] == "factory"]

    # Reads -------------------------------------------------------------------------------
    def get_user(self):
        return {"id": MAINTAINER}

    def list_open_issues(self):
        self.calls.append("list_open_issues")
        result = []
        for issue in self.issues.values():
            if issue["state"] == "open":
                copy = dict(issue)
                copy["labels"] = [{"name": n} for n in sorted(self.labels.get(issue["number"], ()))]
                result.append(copy)
        return result

    def get_issue(self, number):
        return self.issues[number]

    def rate_limited_until(self):
        return 0.0

    def list_repo_comments(self, since):
        self.calls.append("list_repo_comments")
        return [dict(c, issue_url=f"https://api.github.com/repos/o/r/issues/{number}")
                for number, comments in self.comments.items() for c in comments
                if c["updated_at"] >= since]

    def list_issue_comments(self, number, since=None):
        return [dict(c) for c in self.comments.get(number, [])
                if since is None or c["updated_at"] >= since]

    def find_open_pull(self, branch):
        for pull in self.pulls.values():
            if pull["head"] == branch and pull["state"] == "open":
                return pull
        return None

    def get_pull(self, number):
        return self.pulls[number]

    def check_runs(self, sha):
        return self.checks.get(sha, [])

    def latest_completed_run(self, workflow, branch):
        return self.master_run

    def run_jobs(self, run_id):
        return [{"name": "Windows tests", "conclusion": "failure",
                 "steps": [{"name": "dotnet test", "conclusion": "failure"}]}]

    def required_checks(self, branch):
        return {"Windows tests", "Secrets"}

    def list_labels(self):
        return []

    # Mutations ---------------------------------------------------------------------------
    def create_comment(self, number, body):
        self.calls.append("create_comment")
        comment = {"id": self._id(), "body": body, "created_at": iso(self.clock.now()),
                   "updated_at": iso(self.clock.now()),
                   # The factory writes with the maintainer's own token, so GitHub reports the
                   # maintainer's user ID on factory comments too.
                   "user": {"id": MAINTAINER, "login": "factory", "type": "User"}}
        self.comments.setdefault(number, []).append(comment)
        return comment

    def add_labels(self, number, labels):
        self.labels.setdefault(number, set()).update(labels)

    def remove_label(self, number, label):
        self.labels.setdefault(number, set()).discard(label)

    def create_issue(self, title, body, labels):
        self._next_number += 1
        self.add_issue(self._next_number, title, body, labels)
        return {"number": self._next_number}

    def create_pull(self, title, head, base, body):
        self._next_number += 1
        pull = {"number": self._next_number, "node_id": f"PR_{self._next_number}", "head": head,
                "base": base, "title": title, "body": body, "draft": True, "state": "open"}
        self.pulls[self._next_number] = pull
        self.comments.setdefault(self._next_number, [])
        return pull

    def update_pull(self, number, body):
        self.pulls[number]["body"] = body

    def mark_ready(self, node_id):
        self.ready.append(node_id)
        for pull in self.pulls.values():
            if pull["node_id"] == node_id:
                pull["draft"] = False

    def create_label(self, name, color, description):
        pass


assert set(READ_METHODS) | set(MUTATION_METHODS) <= set(dir(FakeGitHub))


def run_git(cwd: Path, *args: str) -> str:
    result = subprocess.run(["git", *args], cwd=cwd, capture_output=True, text=True, check=True)
    return result.stdout


def make_remote(root: Path) -> Path:
    """A bare 'origin' with a small synthetic repository on master."""
    origin = root / "origin.git"
    run_git(root, "init", "--bare", "--initial-branch=master", str(origin))
    seed = root / "seed"
    run_git(root, "clone", str(origin), str(seed))
    files = {
        "AGENTS.md": "# Rules\n",
        "README.md": "# Example\n",
        "tests/OpenSkiTime.Tests/Example.cs": "public class Example {}\n",
        "src/OpenSkiTime.Timing/Clock.cs": "public class Clock {}\n",
        "src/OpenSkiTime.Desktop/View.cs": "public class View {}\n",
    }
    for name, content in files.items():
        path = seed / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8", newline="\n")
    run_git(seed, "add", "-A")
    run_git(seed, "-c", "user.name=Seed", "-c", "user.email=seed@example.invalid", "commit", "-m", "seed")
    run_git(seed, "push", "origin", "master")
    return origin


def new_file_patch(path: str, lines: list[str]) -> str:
    body = "".join(f"+{line}\n" for line in lines)
    return (f"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n"
            f"@@ -0,0 +1,{len(lines)} @@\n{body}")


def envelope(payload: dict[str, Any]) -> bytes:
    """Claude-style JSON envelope around a structured result."""
    return json.dumps({"type": "result", "is_error": False, "result": json.dumps(payload)}).encode()


def agent_result(payload: dict[str, Any], extra: dict[str, bytes] | None = None):
    """A scripted agent run whose output uses the requesting family's real output format."""

    def handler(request):
        if request.family == "claude":
            data = envelope(payload)
        elif request.family == "gemini":
            data = json.dumps({"response": json.dumps(payload)}).encode()
        else:
            data = json.dumps(payload).encode()
        return RunResult("ok", {"agent-output.txt": data, **(extra or {})})

    return handler


def completion(**overrides) -> dict[str, Any]:
    value = {"status": "completed", "summary": "Added a regression test.", "changes": ["test"],
             "tests_run": ["dotnet test"], "test_result": "passed", "out_of_scope": [],
             "learnings": ["Synthetic fixtures keep tests deterministic."], "blocker": ""}
    value.update(overrides)
    return value


def review(verdict="approve", findings=None) -> dict[str, Any]:
    return {"verdict": verdict, "summary": "Reviewed.", "findings": findings or [],
            "scope_check": "inside scope", "test_assessment": "tests prove the behavior"}


def triage(allowed=("tests/OpenSkiTime.Tests/",), risk="low", recommendation="implement"):
    return {
        "recommendation": recommendation, "rationale": "Small and testable.",
        "problem": "Missing regression test.", "reproducibility": "confirmed",
        "product_alignment": "aligned", "user_value": "Fewer regressions.", "duplicates": [],
        "complexity": "small", "regression_risk": "low", "affected_components": ["tests"],
        "questions": [],
        "work_order": {"title": "Add a regression test", "objective": "Cover duplicate impulses.",
                       "scope": ["Add one test class"], "acceptance_criteria": ["The test passes"],
                       "allowed_paths": list(allowed), "constraints": [], "risk_level": risk,
                       "human_verification": [], "allow_dependency_changes": False,
                       "allow_build_changes": False, "desktop_e2e": False,
                       "allow_binary_extensions": []},
    }


VERIFY_OK = json.dumps({"restore": {"exit_code": 0},
                        "test": {"exit_code": 0, "passed": 12, "failed": 0, "skipped": 1}}).encode()


class World:
    """A complete orchestrator wired to fakes and a real local git remote."""

    def __init__(self, script: dict | None = None, **config_overrides):
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        self.clock = FixedClock(START)
        self.cfg = make_config(self.root / "home", **config_overrides)
        self.origin = make_remote(self.root)
        self.gh = FakeGitHub(self.clock)
        self.store = Store(self.cfg.state_dir)
        self.matcher = SecretMatcher(["sk-test-known-secret-value-0001"])
        self.audit = Audit(self.store.root / "audit.jsonl", self.clock, self.matcher)
        self.git = Git(self.cfg.publish_dir, str(self.origin), self.cfg.home / "hooks",
                       credential_helper="")
        self.git.ensure_clone()
        self.backend = FakeBackend(script or self.default_script())
        self.orch = Orchestrator(self.cfg, self.store, self.gh, self.git, self.backend, None,
                                 self.audit, self.clock, None, self.matcher)

    def close(self) -> None:
        self._tmp.cleanup()

    @staticmethod
    def default_script() -> dict:
        patch = new_file_patch("tests/OpenSkiTime.Tests/DuplicateImpulseTests.cs",
                               ["// Synthetic regression test", "public class DuplicateImpulseTests {}"])
        return {
            "triage": agent_result(triage()),
            "develop": agent_result(completion(), {"patch.diff": patch.encode()}),
            "verify": RunResult("ok", {"verify.json": VERIFY_OK}),
            "review": agent_result(review()),
        }

    def record(self, wo="OST-0042"):
        return self.store.load_record(wo)

    def tick(self, seconds: int = 60) -> str:
        self.clock.advance(seconds)
        return self.orch.tick()

    def approve_latest(self, number: int = 42, wo: str = "OST-0042", **kwargs):
        record = self.record(wo)
        latest = record["revisions"][-1]
        self.clock.advance(60)
        return self.gh.user_comment(
            number, f"/factory approve {wo} revision:{latest['revision']} sha256:{latest['sha256']}",
            **kwargs)

    def pass_ci(self, wo="OST-0042"):
        sha = self.record(wo)["task"]["head_sha"]
        self.gh.checks[sha] = [{"id": 1, "name": n, "status": "completed", "conclusion": "success"}
                               for n in self.cfg.required_checks]

    def run_until(self, state: str, wo="OST-0042", limit: int = 20) -> str:
        for _ in range(limit):
            current = (self.record(wo) or {}).get("state")
            if current == state:
                return current
            self.tick()
        return (self.record(wo) or {}).get("state")
