"""Replaying one pipeline step in the VM for diagnostics, without changing the work order."""

import json
import unittest

from helpers import World, agent_result, review
from ostf.backend import RunResult
from ostf.replay import ReplayError, replay


class ReplayTests(unittest.TestCase):
    def setUp(self):
        self.w = World()
        self.w.gh.add_issue(42, "Duplicate impulses", "Two impulses at the same time.", labels=["needs-triage"])
        self.assertEqual(self.w.run_until("proposed"), "proposed")
        self.w.approve_latest()
        self.w.tick()
        self.assertEqual(self.w.run_until("awaiting_ci"), "awaiting_ci")

    def tearDown(self):
        self.w.close()

    def snapshot(self):
        record = json.dumps(self.w.record(), sort_keys=True)
        return record, sum(len(c) for c in self.w.gh.comments.values()), len(self.w.backend.requests)

    def test_verify_replay_runs_the_published_change_and_changes_nothing(self):
        before, comments, runs = self.snapshot()
        summary = replay(self.w.orch, "OST-0042", "verify")
        after, comments_after, runs_after = self.snapshot()
        self.assertEqual(before, after)
        self.assertEqual(comments, comments_after)
        self.assertEqual(runs_after, runs + 1)
        request = self.w.backend.requests[-1]
        self.assertEqual(request.role, "verify")
        self.assertTrue(request.run_id.startswith("replay-ost-0042-verify-"))
        task = self.w.record()["task"]
        # Already published: the branch's whole change is applied to the base commit.
        self.assertEqual(request.head_sha, task["base_sha"])
        self.assertIn(b"diff --git", request.files["patch.diff"])
        self.assertTrue(summary["verification"]["passed"])

    def test_review_replay_uses_the_named_reviewer_and_reports_findings(self):
        self.w.backend.script["review"] = agent_result(review("approve"))
        before, comments, _ = self.snapshot()
        summary = replay(self.w.orch, "OST-0042", "review", family="codex")
        self.assertEqual(self.snapshot()[:2], (before, comments))
        self.assertEqual(self.w.backend.requests[-1].family, "codex")
        self.assertEqual(summary["verdict"], "approve")

    def test_the_author_family_cannot_review_and_unknown_work_is_refused(self):
        developer = self.w.record()["task"]["developer"]
        with self.assertRaises(ReplayError):
            replay(self.w.orch, "OST-0042", "review", family=developer)
        with self.assertRaises(ReplayError):
            replay(self.w.orch, "OST-0999", "verify")
        with self.assertRaises(ReplayError):
            replay(self.w.orch, "OST-0042", "develop")

    def test_a_failed_verification_replay_is_reported_not_recorded(self):
        self.w.backend.script["verify"] = RunResult("failed", {"verify.json": b"{}"})
        before = self.snapshot()[0]
        summary = replay(self.w.orch, "OST-0042", "verify")
        self.assertEqual(summary["status"], "failed")
        self.assertFalse(summary["verification"]["passed"])
        self.assertEqual(self.snapshot()[0], before)


if __name__ == "__main__":
    unittest.main()
