"""Trusted publishing clone. Agent output only ever arrives here as a validated patch file.

Git runs with hooks, fsmonitor and other repository-configurable helpers disabled, and the
orchestrator writes every commit message itself.
"""

from __future__ import annotations

import os
import re
import subprocess
from pathlib import Path
from typing import Callable

_SHA = re.compile(r"^[0-9a-f]{40}$")
_BRANCH = re.compile(r"^factory/[a-z0-9][a-z0-9._-]{0,80}$")


class GitError(RuntimeError):
    def __init__(self, message: str, transient: bool = False):
        super().__init__(message)
        self.transient = transient


class MergeConflict(GitError):
    def __init__(self, paths: list[str]):
        super().__init__("merge conflict in " + ", ".join(paths[:10]))
        self.paths = paths


# Network and server-side failures of git transport: retried on the next tick, never blocking.
_TRANSIENT_GIT = re.compile(
    r"(?i)could not resolve host|unable to access|failed to connect|connection (reset|refused|timed out)"
    r"|operation timed out|timed out|rpc failed|early eof|remote end hung up|http (5\d\d|429)"
    r"|the requested url returned error: (5\d\d|429)|ssl|tls|temporary failure|network is unreachable")


class Git:
    def __init__(self, workdir: Path, remote_url: str, hooks_dir: Path,
                 credential_helper: str = "!gh auth git-credential",
                 run: Callable[..., subprocess.CompletedProcess] = subprocess.run):
        self.workdir = workdir
        self.remote_url = remote_url
        self.hooks_dir = hooks_dir
        self.credential_helper = credential_helper
        self._run = run

    def _base_args(self) -> list[str]:
        args = [
            "git",
            "-c", f"core.hooksPath={self.hooks_dir.as_posix()}",
            "-c", "core.fsmonitor=false",
            "-c", "core.autocrlf=false",
            "-c", "core.symlinks=false",
            "-c", "protocol.file.allow=user",
            "-c", "credential.helper=",
        ]
        if self.credential_helper:
            args += ["-c", f"credential.helper={self.credential_helper}"]
        return args

    def git(self, *args: str, cwd: Path | None = None, input_text: str | None = None,
            check: bool = True, timeout: int = 600) -> str:
        env = dict(os.environ)
        env["GIT_TERMINAL_PROMPT"] = "0"
        env.pop("GIT_DIR", None)
        env.pop("GIT_WORK_TREE", None)
        result = self._run(self._base_args() + list(args), cwd=str(cwd or self.workdir),
                           capture_output=True, text=True, encoding="utf-8", input=input_text,
                           env=env, timeout=timeout)
        if check and result.returncode != 0:
            stderr = result.stderr.strip()
            raise GitError(f"git {' '.join(args[:3])} failed: {stderr[:800]}",
                           transient=bool(_TRANSIENT_GIT.search(stderr)))
        return result.stdout

    def binary_diff(self, base_sha: str, head_sha: str) -> bytes:
        """`git diff --binary base...head` as raw bytes (CRLF and binary content intact)."""
        if not (_SHA.match(base_sha) and _SHA.match(head_sha)):
            raise GitError("invalid commit")
        env = dict(os.environ)
        env["GIT_TERMINAL_PROMPT"] = "0"
        env.pop("GIT_DIR", None)
        env.pop("GIT_WORK_TREE", None)
        args = ["diff", "--binary", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames",
                f"{base_sha}...{head_sha}"]
        result = self._run(self._base_args() + args, cwd=str(self.workdir), capture_output=True,
                           env=env, timeout=600)
        if result.returncode != 0:
            stderr = (result.stderr or b"").decode("utf-8", "replace").strip()
            raise GitError(f"git diff failed: {stderr[:800]}",
                           transient=bool(_TRANSIENT_GIT.search(stderr)))
        return result.stdout

    # Setup ------------------------------------------------------------------------------
    def ensure_clone(self) -> None:
        self.hooks_dir.mkdir(parents=True, exist_ok=True)
        if (self.workdir / ".git").is_dir():
            self.git("remote", "set-url", "origin", self.remote_url)
            return
        self.workdir.parent.mkdir(parents=True, exist_ok=True)
        self.git("clone", "--no-hardlinks", self.remote_url, str(self.workdir),
                 cwd=self.workdir.parent, timeout=1800)

    def fetch(self) -> None:
        if not (self.workdir / ".git").is_dir():
            self.ensure_clone()
        self.git("fetch", "--prune", "origin", timeout=900)

    def remote_sha(self, branch: str) -> str | None:
        out = self.git("ls-remote", "origin", f"refs/heads/{branch}").strip()
        if not out:
            return None
        sha = out.split()[0]
        if not _SHA.match(sha):
            raise GitError("unexpected ls-remote output")
        return sha

    def rev_tree(self, ref: str) -> str:
        return self.git("rev-parse", f"{ref}^{{tree}}").strip()

    def rev(self, ref: str) -> str:
        sha = self.git("rev-parse", "--verify", f"{ref}^{{commit}}").strip()
        if not _SHA.match(sha):
            raise GitError(f"cannot resolve {ref}")
        return sha

    def _clean_checkout(self, sha: str, branch: str) -> None:
        self.git("reset", "--hard")
        self.git("clean", "-fdx")
        self.git("checkout", "-B", branch, sha)

    # Branches ---------------------------------------------------------------------------
    def start_branch(self, branch: str, base_sha: str, message: str, author: tuple[str, str]) -> str:
        """Create the task branch with an empty start commit (needed to open a Draft PR)."""
        if not _BRANCH.match(branch) or not _SHA.match(base_sha):
            raise GitError("invalid branch or base")
        existing = self.remote_sha(branch)
        if existing:
            # Adopt only the factory's own start commit: an empty commit directly on the base
            # with the expected message. Anything else would bypass patch validation.
            self.fetch()
            parents = self.git("rev-list", "--parents", "-n", "1", existing).split()[1:]
            same_tree = self.rev_tree(existing) == self.rev_tree(base_sha)
            if parents != [base_sha] or not same_tree or self.head_message(existing).strip() != message.strip():
                raise GitError(f"existing branch {branch} is not the factory's start commit")
            return existing
        self._clean_checkout(base_sha, branch)
        self._commit(message, author, allow_empty=True)
        sha = self.rev("HEAD")
        self.git("push", "origin", f"HEAD:refs/heads/{branch}")
        return sha

    def changed_files(self, base_sha: str, head_sha: str) -> list[tuple[str, str]]:
        out = self.git("diff", "--name-status", "--no-renames", "-z", f"{base_sha}..{head_sha}")
        parts = [p for p in out.split("\0") if p]
        return [(parts[i], parts[i + 1]) for i in range(0, len(parts) - 1, 2)]

    def diff(self, base_sha: str, head_sha: str) -> str:
        if not (_SHA.match(base_sha) and _SHA.match(head_sha)):
            raise GitError("invalid commit")
        return self.git("diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames",
                        f"{base_sha}...{head_sha}")

    def bundle(self, branch: str, head_sha: str, out_path: Path) -> None:
        """Bundle the branch head (it contains the base commit as an ancestor)."""
        if not _SHA.match(head_sha):
            raise GitError("invalid head")
        self.git("branch", "-f", "factory-bundle", head_sha)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        self.git("bundle", "create", str(out_path), "factory-bundle", timeout=900)

    # Publishing -------------------------------------------------------------------------
    def apply_and_commit(self, branch: str, expected_head: str, patch_path: Path, message: str,
                         author: tuple[str, str],
                         validate: Callable[[list[tuple[str, str]]], list[str]]) -> str:
        """Apply a validated patch on top of the expected head, re-validate, commit, push."""
        remote = self.remote_sha(branch)
        if remote != expected_head:
            raise GitError(f"remote branch head {remote} is not the expected {expected_head}")
        self.fetch()
        self._clean_checkout(expected_head, branch)
        self.git("apply", "--check", "--index", "--whitespace=nowarn", str(patch_path))
        self.git("apply", "--index", "--whitespace=nowarn", str(patch_path))
        violations = self.checked_changes(validate, "--cached")
        if violations:
            self.git("reset", "--hard")
            raise GitError("post-apply validation failed: " + "; ".join(violations))
        self._commit(message, author)
        sha = self.rev("HEAD")
        # Plain push: never forced, so it fails if the branch moved.
        self.git("push", "origin", f"HEAD:refs/heads/{branch}")
        return sha

    def merge_base_branch(self, branch: str, expected_head: str, base_sha: str, message: str,
                          author: tuple[str, str],
                          validate: Callable[[list[tuple[str, str]]], list[str]],
                          push: bool = True) -> str:
        """Merge the base branch commit into the task branch and push the merge commit (with
        push=False only the local merge is made, to compare it with a pushed one).

        Changelog files merge with git's built-in union driver (both sides' new entries stay).
        Any other conflict aborts the merge and raises MergeConflict with the paths. The merged
        branch is validated against the base like a patch: only the task's own allowed paths
        may differ from it."""
        if not (_BRANCH.match(branch) and _SHA.match(expected_head) and _SHA.match(base_sha)):
            raise GitError("invalid branch, head or base")
        if push:
            remote = self.remote_sha(branch)
            if remote != expected_head:
                raise GitError(f"remote branch head {remote} is not the expected {expected_head}")
            self.fetch()
        self._clean_checkout(expected_head, "factory-merge" if not push else branch)
        info = self.workdir / ".git" / "info"
        info.mkdir(parents=True, exist_ok=True)
        (info / "attributes").write_text("CHANGELOG*.md merge=union\n", encoding="utf-8")
        name, email = author
        self.git("-c", f"user.name={name}", "-c", f"user.email={email}", "merge", "--no-ff",
                 "--no-edit", "-m", message, base_sha, check=False)
        conflicts = [p for p in self.git("diff", "--name-only", "--diff-filter=U", "-z").split("\0") if p]
        parents = self.git("rev-list", "--parents", "-n", "1", "HEAD").split()[1:]
        if conflicts or parents != [expected_head, base_sha]:
            self.git("merge", "--abort", check=False)
            self.git("reset", "--hard")
            if conflicts:
                raise MergeConflict(conflicts)
            raise GitError("merging the base branch did not create a merge commit")
        violations = self.checked_changes(validate, base_sha, "HEAD")
        if violations:
            self.git("reset", "--hard", expected_head)
            raise GitError("post-merge validation failed: " + "; ".join(violations))
        sha = self.rev("HEAD")
        if push:
            self.git("push", "origin", f"HEAD:refs/heads/{branch}")
        return sha

    def raw_changes(self, *spec: str) -> list[tuple[str, str, str, str]]:
        """(old mode, new mode, status, path) for each change, from `git diff --raw`."""
        out = self.git("diff", "--raw", "--no-renames", "--no-abbrev", "-z", *spec)
        parts = [p for p in out.split("\0") if p]
        changes = []
        for i in range(0, len(parts) - 1, 2):
            fields = parts[i].lstrip(":").split()
            changes.append((fields[0], fields[1], fields[4], parts[i + 1]))
        return changes

    def checked_changes(self, validate: Callable[[list[tuple[str, str]]], list[str]],
                        *spec: str) -> list[str]:
        """Policy problems in an applied change: paths through `validate`, modes here."""
        changes = self.raw_changes(*spec)
        problems = validate([(status, path) for _old, _new, status, path in changes])
        for _old, new, status, path in changes:
            if new not in ("100644", "000000"):
                problems.append(f"{path}: file mode {new} after applying ({status})")
        return problems

    def is_commit_of_patch(self, commit: str, parent: str, patch_path: Path, marker: str) -> bool:
        """True only for a single-parent commit on `parent` whose tree is exactly the result of
        applying the already validated and verified patch, with the factory's run marker."""
        if not (_SHA.match(commit) and _SHA.match(parent)):
            return False
        parents = self.git("rev-list", "--parents", "-n", "1", commit).split()
        if parents[1:] != [parent] or marker not in self.head_message(commit):
            return False
        self._clean_checkout(parent, "factory-adopt-check")
        try:
            self.git("apply", "--index", "--whitespace=nowarn", str(patch_path))
            expected = self.git("write-tree").strip()
        finally:
            self.git("reset", "--hard")
        return expected == self.rev_tree(commit)

    def head_message(self, sha: str) -> str:
        return self.git("log", "-1", "--format=%B", sha)

    def _commit(self, message: str, author: tuple[str, str], allow_empty: bool = False) -> None:
        name, email = author
        args = ["-c", f"user.name={name}", "-c", f"user.email={email}", "commit", "-F", "-"]
        if allow_empty:
            args.insert(-2, "--allow-empty")
        self.git(*args, input_text=message)
