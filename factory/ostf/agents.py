"""Provider adapters: how each CLI is invoked inside the VM and how its output is read.

Flags were checked against the installed versions (Claude Code 2.1.332, Codex CLI 0.172.0,
Antigravity agy 1.5.19). The VM is the sandbox, so the CLIs' own approval prompts are turned
off there; that is never done on the host.
"""

from __future__ import annotations

import json
import re
from typing import Any

from .backend import GuestCommand
from .config import FamilyConfig

PROMPT_LINE = "Read C:\\ostf\\in\\prompt.md and follow its instructions exactly."
USAGE_LIMIT = re.compile(
    r"(?i)(usage limit|rate[- ]limit|quota (exceeded|exhausted)|resource[_ ]exhausted|"
    r"too many requests|\b429\b|limit (has been )?reached|out of credits|insufficient_quota)"
)


def extract_json_object(text: str) -> dict[str, Any] | None:
    """First JSON object in text (agents sometimes wrap JSON in prose or code fences)."""
    decoder = json.JSONDecoder()
    for match in re.finditer(r"\{", text):
        try:
            value, _ = decoder.raw_decode(text, match.start())
        except json.JSONDecodeError:
            continue
        if isinstance(value, dict):
            return value
    return None


class Adapter:
    family = ""

    def __init__(self, config: FamilyConfig):
        self.config = config

    def command(self, role: str, timeout: int) -> GuestCommand:
        raise NotImplementedError

    def parse(self, output: str) -> dict[str, Any] | None:
        raise NotImplementedError

    def usage_limited(self, text: str) -> bool:
        return bool(USAGE_LIMIT.search(text[-20_000:]))


class ClaudeAdapter(Adapter):
    family = "claude"

    def command(self, role: str, timeout: int) -> GuestCommand:
        args = [
            "-p", PROMPT_LINE,
            "--output-format", "json",
            "--json-schema", "{{SCHEMA_JSON}}",
            "--permission-mode", "bypassPermissions",
            "--strict-mcp-config", "--mcp-config", '{"mcpServers":{}}',
            "--setting-sources", "",
            "--no-session-persistence",
            "--disable-slash-commands",
        ]
        if self.config.model:
            args += ["--model", self.config.model]
        if self.config.effort:
            args += ["--effort", self.config.effort]
        if role == "develop":
            args += list(self.config.develop_args)
        env = (("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1"), ("DISABLE_AUTOUPDATER", "1"),
               ("DISABLE_TELEMETRY", "1"))
        return GuestCommand("claude", tuple(args), env, "stdout")

    def parse(self, output: str) -> dict[str, Any] | None:
        envelope = extract_json_object(output)
        if envelope is None:
            return None
        if envelope.get("is_error"):
            return None
        structured = envelope.get("structured_output")
        if isinstance(structured, dict):
            return structured
        result = envelope.get("result")
        if isinstance(result, str):
            return extract_json_object(result)
        return None


class CodexAdapter(Adapter):
    family = "codex"

    def command(self, role: str, timeout: int) -> GuestCommand:
        args = [
            "exec",
            "--dangerously-bypass-approvals-and-sandbox",
            "--ephemeral", "--ignore-user-config", "--ignore-rules", "--skip-git-repo-check",
            "--output-schema", "{{SCHEMA_FILE}}",
            "-o", "{{OUT_FILE}}",
            "-C", "{{REPO}}",
        ]
        if self.config.model:
            args += ["-m", self.config.model]
        if role == "develop":
            args += list(self.config.develop_args)
        args.append(PROMPT_LINE)
        return GuestCommand("codex", tuple(args), (("CODEX_HOME", "{{CRED}}"),), "file")

    def parse(self, output: str) -> dict[str, Any] | None:
        return extract_json_object(output)


GEMINI_READ_TOOLS = ("read_file", "view_file", "view_file_outline", "view_code_item", "list_dir",
                     "grep_search", "find_by_name", "codebase_search")
# Path forms verified to unlock the read tools in agy 1.5.19 headless mode inside the VM ("/"
# alone does not). Reads are confined to the disposable VM, whose only disk this covers.
GEMINI_READ_TARGETS = ("/", "C:/", "C:\\", "C:/**", "**")


class GeminiAdapter(Adapter):
    family = "gemini"

    def command(self, role: str, timeout: int) -> GuestCommand:
        args = [
            "-p", PROMPT_LINE,
            "--output-format", "json",
            "--json-schema", "{{SCHEMA_FILE}}",
            "--new-project",
            "--print-timeout", f"{max(60, timeout - 60)}s",
            "--model", self.config.model or "gemini-4-neon-high",
        ]
        if role == "develop":
            # The headless mode that may run builds is set explicitly by the maintainer after
            # `factory doctor --providers` has verified it inside the VM.
            args += ["--mode", "accept-edits", *self.config.develop_args]
        else:
            # Headless mode denies every tool that has no allow rule, including reading the
            # prompt file. Reviews and triage may only read and search; nothing that edits files,
            # runs commands or fetches URLs is allowed.
            args += ["--mode", "plan", "--sandbox", "--settings",
                     json.dumps({"permissions": {"allow": [
                         f"{tool}({target})" for tool in GEMINI_READ_TOOLS
                         for target in GEMINI_READ_TARGETS]}})]
        if self.config.effort:
            args += ["--effort", self.config.effort]
        return GuestCommand("agy", tuple(args), (), "stdout")

    def parse(self, output: str) -> dict[str, Any] | None:
        envelope = extract_json_object(output)
        if envelope is None:
            return None
        for key in ("structured_output", "result", "response", "text", "output"):
            value = envelope.get(key)
            if isinstance(value, dict):
                return value
            if isinstance(value, str):
                inner = extract_json_object(value)
                if inner is not None:
                    return inner
        return envelope


ADAPTERS = {"claude": ClaudeAdapter, "codex": CodexAdapter, "gemini": GeminiAdapter}


def adapter_for(config: FamilyConfig) -> Adapter:
    return ADAPTERS[config.name](config)
