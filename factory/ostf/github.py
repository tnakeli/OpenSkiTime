"""Minimal GitHub REST client (urllib) with an explicit, closed set of operations.

There are deliberately no methods to merge, release, deploy, change repository settings or
rulesets, or delete anything. ReadOnlyGitHub turns every mutation into a logged no-op for
dry runs.
"""

from __future__ import annotations

import json
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request
from typing import Any, Callable

API = "https://api.github.com"

READ_METHODS = (
    "get_user", "list_open_issues", "get_issue", "list_issue_comments", "find_open_pull",
    "get_pull", "check_runs", "latest_completed_run", "run_jobs", "required_checks", "list_labels",
    "rate_limited_until", "list_repo_comments",
)
MUTATION_METHODS = (
    "create_comment", "add_labels", "remove_label", "create_issue", "create_pull", "update_pull",
    "mark_ready", "create_label",
)


class GitHubError(RuntimeError):
    def __init__(self, message: str, status: int = 0, rate_limited: bool = False):
        super().__init__(message)
        self.status = status
        self.rate_limited = rate_limited


RATE_LIMIT_FALLBACK_SECONDS = 600


def _rate_limit_reset(status: int, headers: dict[str, str], detail: str, now: float) -> float | None:
    """The time a rate-limited request may be tried again, or None when it was not limited."""
    if status not in (403, 429):
        return None
    retry_after = headers.get("retry-after", "")
    if retry_after.isdigit():
        return now + int(retry_after)
    limited = headers.get("x-ratelimit-remaining") == "0" or "rate limit" in detail.lower()
    if not limited:
        return None
    reset = headers.get("x-ratelimit-reset", "")
    if reset.isdigit() and int(reset) > now:
        return int(reset) + 5.0
    return now + RATE_LIMIT_FALLBACK_SECONDS


def token_from_gh(run: Callable[..., subprocess.CompletedProcess] = subprocess.run) -> str:
    result = run(["gh", "auth", "token"], capture_output=True, text=True, timeout=30)
    token = (result.stdout or "").strip()
    if result.returncode != 0 or not token:
        raise GitHubError("gh auth token failed; run 'gh auth login' first")
    return token


class RestGitHub:
    def __init__(self, repo: str, token: str, opener: Callable[..., Any] | None = None,
                 sleep: Callable[[float], None] = time.sleep,
                 clock: Callable[[], float] = time.time):
        self.repo = repo
        self._token = token
        self._open = opener or urllib.request.urlopen
        self._sleep = sleep
        self._clock = clock
        self._limited_until = 0.0

    def rate_limited_until(self) -> float:
        """While GitHub's rate limit is exhausted, the time it resets (no request is sent before
        then); otherwise 0."""
        return self._limited_until if self._limited_until > self._clock() else 0.0

    # Transport ---------------------------------------------------------------------------
    def _request(self, method: str, path: str, body: Any = None, *, retry: bool = True,
                 raw: bool = False) -> tuple[Any, dict[str, str]]:
        url = path if path.startswith("https://") else API + path
        if not url.startswith(API + "/"):
            raise GitHubError(f"refusing request outside the GitHub API: {url}")
        if self.rate_limited_until():
            raise GitHubError(f"{method} {path} not sent: the GitHub rate limit is exhausted",
                              429, rate_limited=True)
        data = None if body is None else json.dumps(body).encode("utf-8")
        attempts = 3 if (retry and method == "GET") else 1
        for attempt in range(attempts):
            request = urllib.request.Request(url, data=data, method=method)
            request.add_header("Authorization", f"Bearer {self._token}")
            request.add_header("Accept", "application/vnd.github+json")
            request.add_header("X-GitHub-Api-Version", "2022-11-28")
            request.add_header("User-Agent", "openskitime-factory")
            if data is not None:
                request.add_header("Content-Type", "application/json")
            try:
                with self._open(request, timeout=60) as response:
                    payload = response.read()
                    headers = {k.lower(): v for k, v in response.headers.items()}
                    if raw:
                        return payload, headers
                    return (json.loads(payload) if payload else None), headers
            except urllib.error.HTTPError as error:
                status = error.code
                detail = error.read()[:500].decode("utf-8", "replace")
                headers = {k.lower(): v for k, v in (error.headers or {}).items()}
                reset = _rate_limit_reset(status, headers, detail, self._clock())
                if reset is not None:
                    # Every further request would fail too: stop sending until the reset.
                    self._limited_until = reset
                    raise GitHubError(f"{method} {path} failed with HTTP {status}: {detail}",
                                      status, rate_limited=True)
                if status in (500, 502, 503, 504) and attempt + 1 < attempts:
                    self._sleep(2 ** (attempt + 1))
                    continue
                raise GitHubError(f"{method} {path} failed with HTTP {status}: {detail}", status)
            except urllib.error.URLError as error:
                if attempt + 1 < attempts:
                    self._sleep(2 ** (attempt + 1))
                    continue
                raise GitHubError(f"{method} {path} failed: {error.reason}")
        raise GitHubError(f"{method} {path} failed")

    def _paged(self, path: str, key: str | None = None, limit: int = 1000) -> list[Any]:
        items: list[Any] = []
        url: str | None = path
        while url and len(items) < limit:
            payload, headers = self._request("GET", url)
            page = payload[key] if key else payload
            items.extend(page)
            url = None
            for part in headers.get("link", "").split(","):
                if 'rel="next"' in part:
                    url = part[part.index("<") + 1: part.index(">")]
        return items[:limit]

    def _repo(self, suffix: str) -> str:
        return f"/repos/{self.repo}{suffix}"

    # Reads -------------------------------------------------------------------------------
    def get_user(self) -> dict[str, Any]:
        return self._request("GET", "/user")[0]

    def list_open_issues(self) -> list[dict[str, Any]]:
        items = self._paged(self._repo("/issues?state=open&per_page=100&sort=created&direction=asc"))
        return [i for i in items if "pull_request" not in i]

    def get_issue(self, number: int) -> dict[str, Any]:
        return self._request("GET", self._repo(f"/issues/{int(number)}"))[0]

    def list_issue_comments(self, number: int, since: str | None = None) -> list[dict[str, Any]]:
        """Comments updated at or after `since` (all when None), without truncation."""
        query = "?per_page=100"
        if since:
            query += "&since=" + urllib.parse.quote(since, safe="")
        return self._paged(self._repo(f"/issues/{int(number)}/comments{query}"), limit=1_000_000)

    def list_repo_comments(self, since: str) -> list[dict[str, Any]]:
        """Every issue and pull request comment of the repository updated at or after `since`:
        one request per tick tells which issues need their comments read."""
        query = "?per_page=100&sort=updated&direction=asc&since=" + urllib.parse.quote(since, safe="")
        return self._paged(self._repo(f"/issues/comments{query}"), limit=1_000_000)

    def find_open_pull(self, branch: str) -> dict[str, Any] | None:
        owner = self.repo.split("/", 1)[0]
        head = urllib.parse.quote(f"{owner}:{branch}", safe="")
        pulls = self._request("GET", self._repo(f"/pulls?state=open&head={head}"))[0]
        return pulls[0] if pulls else None

    def get_pull(self, number: int) -> dict[str, Any]:
        return self._request("GET", self._repo(f"/pulls/{int(number)}"))[0]

    def check_runs(self, sha: str) -> list[dict[str, Any]]:
        return self._paged(self._repo(f"/commits/{sha}/check-runs?per_page=100"), "check_runs")

    def latest_completed_run(self, workflow: str, branch: str) -> dict[str, Any] | None:
        query = f"?branch={urllib.parse.quote(branch)}&status=completed&per_page=1"
        payload = self._request("GET", self._repo(f"/actions/workflows/{workflow}/runs{query}"))[0]
        runs = payload.get("workflow_runs") or []
        return runs[0] if runs else None

    def run_jobs(self, run_id: int) -> list[dict[str, Any]]:
        return self._paged(self._repo(f"/actions/runs/{int(run_id)}/jobs?per_page=100"), "jobs")

    def required_checks(self, branch: str) -> set[str]:
        contexts: set[str] = set()
        for ruleset in self._request("GET", self._repo("/rulesets"))[0]:
            detail = self._request("GET", self._repo(f"/rulesets/{int(ruleset['id'])}"))[0]
            includes = ((detail.get("conditions") or {}).get("ref_name") or {}).get("include") or []
            if f"refs/heads/{branch}" not in includes and "~DEFAULT_BRANCH" not in includes:
                continue
            for rule in detail.get("rules") or []:
                if rule.get("type") == "required_status_checks":
                    for check in (rule.get("parameters") or {}).get("required_status_checks", []):
                        contexts.add(check["context"])
        return contexts

    def list_labels(self) -> list[dict[str, Any]]:
        return self._paged(self._repo("/labels?per_page=100"))

    # Mutations ---------------------------------------------------------------------------
    def create_comment(self, number: int, body: str) -> dict[str, Any]:
        return self._request("POST", self._repo(f"/issues/{int(number)}/comments"), {"body": body})[0]

    def add_labels(self, number: int, labels: list[str]) -> None:
        self._request("POST", self._repo(f"/issues/{int(number)}/labels"), {"labels": labels})

    def remove_label(self, number: int, label: str) -> None:
        try:
            name = urllib.parse.quote(label, safe="")
            self._request("DELETE", self._repo(f"/issues/{int(number)}/labels/{name}"))
        except GitHubError as error:
            if error.status != 404:
                raise

    def create_issue(self, title: str, body: str, labels: list[str]) -> dict[str, Any]:
        payload = {"title": title, "body": body, "labels": labels}
        return self._request("POST", self._repo("/issues"), payload)[0]

    def create_pull(self, title: str, head: str, base: str, body: str) -> dict[str, Any]:
        payload = {"title": title, "head": head, "base": base, "body": body, "draft": True,
                   "maintainer_can_modify": True}
        return self._request("POST", self._repo("/pulls"), payload)[0]

    def update_pull(self, number: int, body: str) -> None:
        self._request("PATCH", self._repo(f"/pulls/{int(number)}"), {"body": body})

    def mark_ready(self, node_id: str) -> None:
        query = ("mutation($id: ID!) { markPullRequestReadyForReview(input: {pullRequestId: $id})"
                 " { pullRequest { isDraft } } }")
        payload, _ = self._request("POST", "/graphql", {"query": query, "variables": {"id": node_id}})
        if payload and payload.get("errors"):
            raise GitHubError(f"markPullRequestReadyForReview failed: {payload['errors']}")

    def create_label(self, name: str, color: str, description: str) -> None:
        payload = {"name": name, "color": color, "description": description}
        self._request("POST", self._repo("/labels"), payload)


class ReadOnlyGitHub:
    """Delegates reads; records mutations instead of performing them (dry run)."""

    def __init__(self, inner: Any, on_mutation: Callable[[str, dict[str, Any]], None]):
        self._inner = inner
        self._on_mutation = on_mutation
        self._counter = 0
        self.mutations: list[tuple[str, dict[str, Any]]] = []

    def __getattr__(self, name: str) -> Any:
        if name in READ_METHODS:
            return getattr(self._inner, name)
        if name in MUTATION_METHODS:
            return lambda *args, **kwargs: self._record(name, args, kwargs)
        raise AttributeError(name)

    def _record(self, name: str, args: tuple, kwargs: dict) -> Any:
        self._counter += 1
        detail = {"args": [a if not isinstance(a, str) else a[:200] for a in args], **{
            k: (v[:200] if isinstance(v, str) else v) for k, v in kwargs.items()}}
        self.mutations.append((name, detail))
        self._on_mutation(name, detail)
        fake_id = -self._counter
        if name == "create_comment":
            return {"id": fake_id, "created_at": "1970-01-01T00:00:00Z", "html_url": ""}
        if name == "create_issue":
            return {"number": fake_id, "html_url": ""}
        if name == "create_pull":
            return {"number": fake_id, "node_id": "dry-run", "html_url": ""}
        return None
