import json
import unittest

from helpers import START  # noqa: F401
from ostf.agents import ClaudeAdapter, CodexAdapter, GeminiAdapter, extract_json_object
from ostf.config import FamilyConfig


class AdapterTests(unittest.TestCase):
    def test_claude_runs_without_mcp_or_user_settings(self):
        cmd = ClaudeAdapter(FamilyConfig("claude")).command("develop", 600)
        args = list(cmd.args)
        self.assertEqual(cmd.exe, "claude")
        self.assertIn("--strict-mcp-config", args)
        self.assertEqual(args[args.index("--setting-sources") + 1], "")
        self.assertEqual(args[args.index("--mcp-config") + 1], '{"mcpServers":{}}')

    def test_codex_ignores_user_config(self):
        args = CodexAdapter(FamilyConfig("codex")).command("review", 600).args
        self.assertIn("--ignore-user-config", args)
        self.assertIn("--ephemeral", args)

    def test_gemini_reviews_in_plan_mode_and_never_skips_permissions_by_default(self):
        review = GeminiAdapter(FamilyConfig("gemini")).command("review", 600).args
        self.assertIn("plan", review)
        develop = GeminiAdapter(FamilyConfig("gemini")).command("develop", 600).args
        self.assertNotIn("--dangerously-skip-permissions", develop)
        self.assertIn("accept-edits", develop)

    def test_gemini_read_roles_may_only_read_and_search(self):
        args = list(GeminiAdapter(FamilyConfig("gemini")).command("review", 600).args)
        rules = json.loads(args[args.index("--settings") + 1])["permissions"]["allow"]
        tools = {rule.split("(", 1)[0] for rule in rules}
        self.assertIn("read_file", tools)
        for forbidden in ("run_command", "write_to_file", "replace_file_content",
                          "multi_replace_file_content", "read_url_content", "search_web"):
            self.assertNotIn(forbidden, tools)
        develop = GeminiAdapter(FamilyConfig("gemini")).command("develop", 600).args
        self.assertNotIn("--settings", develop)

    def test_parsing_structured_output(self):
        payload = {"verdict": "approve"}
        claude = json.dumps({"type": "result", "is_error": False, "structured_output": payload})
        self.assertEqual(ClaudeAdapter(FamilyConfig("claude")).parse(claude), payload)
        wrapped = json.dumps({"is_error": False, "result": "Here:\n```json\n" + json.dumps(payload) + "\n```"})
        self.assertEqual(ClaudeAdapter(FamilyConfig("claude")).parse(wrapped), payload)
        self.assertIsNone(ClaudeAdapter(FamilyConfig("claude")).parse(json.dumps({"is_error": True, "result": "x"})))
        self.assertEqual(CodexAdapter(FamilyConfig("codex")).parse(json.dumps(payload)), payload)
        self.assertEqual(GeminiAdapter(FamilyConfig("gemini")).parse(json.dumps({"response": json.dumps(payload)})), payload)

    def test_usage_limit_detection(self):
        adapter = CodexAdapter(FamilyConfig("codex"))
        self.assertTrue(adapter.usage_limited("Error: You've hit your usage limit. Try again later."))
        self.assertTrue(adapter.usage_limited("HTTP 429 Too Many Requests"))
        self.assertFalse(adapter.usage_limited("All tests passed"))

    def test_output_schemas_are_accepted_by_the_cli_validators(self):
        # Claude Code rejects a draft 2020-12 "$schema" reference; the schemas carry none.
        from ostf.schemas import load_schema

        for name in ("completion", "review", "triage"):
            schema = load_schema(name)
            self.assertNotIn("$schema", schema)
            self.assertEqual(schema["type"], "object")
            self.assertFalse(schema["additionalProperties"])

    def test_extract_json_object(self):
        self.assertEqual(extract_json_object('noise {"a": 1} {"b": 2}'), {"a": 1})
        self.assertIsNone(extract_json_object("no json"))


if __name__ == "__main__":
    unittest.main()
