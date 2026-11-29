import unittest

from helpers import MAINTAINER, OUTSIDER  # noqa: F401
from ostf.approval import Command, evaluate_approval, parse_command, trusted_command_problem
from ostf.render import MARKER

HASH = "a" * 64


def comment(body, user_id=MAINTAINER, user_type="User", created="2026-12-01T10:00:00Z",
            updated=None, cid=5000):
    return {"id": cid, "body": body, "created_at": created, "updated_at": updated or created,
            "user": {"id": user_id, "login": "tnakeli", "type": user_type}}


def record(state="proposed"):
    return {"work_order": "OST-0042", "state": state,
            "revisions": [{"revision": 1, "sha256": HASH, "presented_at": "2026-12-01T09:00:00Z"}]}


class ParseTests(unittest.TestCase):
    def test_exact_command_is_parsed(self):
        cmd = parse_command(f"/factory approve OST-0042 revision:1 sha256:{HASH}\r\n")
        self.assertEqual((cmd.kind, cmd.work_order, cmd.revision, cmd.sha256), ("approve", "OST-0042", 1, HASH))

    def test_quoted_embedded_or_decorated_commands_are_not_commands(self):
        for body in (f"> /factory approve OST-0042 revision:1 sha256:{HASH}",
                     f"LGTM\n/factory approve OST-0042 revision:1 sha256:{HASH}",
                     f"`/factory approve OST-0042 revision:1 sha256:{HASH}`",
                     f"/factory approve OST-0042 revision:1 sha256:{HASH} please",
                     f"/factory approve OST-0042 revision:1 sha256:{HASH.upper()}",
                     "/factory approve OST-0042 revision:1",
                     "/factory  approve OST-0042 revision:1 sha256:" + HASH):
            with self.subTest(body=body):
                self.assertIsNone(parse_command(body))

    def test_propose_requires_json_block(self):
        cmd = parse_command('/factory propose OST-0042\n```json\n{"title": "x"}\n```')
        self.assertEqual(cmd.payload, {"title": "x"})
        self.assertIsNone(parse_command("/factory propose OST-0042\n```json\n{bad\n```"))


class TrustTests(unittest.TestCase):
    def test_allowlisted_unedited_comment_is_trusted(self):
        self.assertIsNone(trusted_command_problem(comment("x"), (MAINTAINER,), set()))

    def test_unauthorized_and_spoofed_identities_are_rejected(self):
        spoof = comment("x", user_id=OUTSIDER)
        spoof["user"]["login"] = "tnakeli"  # same login, different immutable ID
        self.assertIn("allowlisted", trusted_command_problem(spoof, (MAINTAINER,), set()))
        self.assertIsNotNone(trusted_command_problem(comment("x", user_type="Bot"), (MAINTAINER,), set()))
        no_id = comment("x")
        no_id["user"].pop("id")
        self.assertIsNotNone(trusted_command_problem(no_id, (MAINTAINER,), set()))
        self.assertIsNotNone(trusted_command_problem(comment("x", user_id=True), (1,), set()))

    def test_edited_comment_is_rejected(self):
        edited = comment("x", updated="2026-12-01T10:05:00Z")
        self.assertIn("edited", trusted_command_problem(edited, (MAINTAINER,), set()))

    def test_factory_comments_are_never_commands_even_with_the_maintainer_id(self):
        self.assertIsNotNone(trusted_command_problem(comment(MARKER + "\nx"), (MAINTAINER,), set()))
        self.assertIsNotNone(trusted_command_problem(comment("x", cid=9), (MAINTAINER,), {9}))


class EvaluateTests(unittest.TestCase):
    def approve(self, revision=1, digest=HASH, created="2026-12-01T10:00:00Z", cid=5000):
        return Command("approve", "OST-0042", revision, digest), comment("", created=created, cid=cid)

    def test_matching_approval_is_accepted_and_bound(self):
        cmd, c = self.approve()
        decision = evaluate_approval(cmd, c, record(), HASH, set())
        self.assertTrue(decision.accepted)
        self.assertEqual(decision.approval, {"work_order": "OST-0042", "revision": 1, "sha256": HASH,
                                             "maintainer_id": MAINTAINER, "comment_id": 5000,
                                             "approved_at": "2026-12-01T10:00:00Z"})

    def test_hash_mismatch_is_rejected(self):
        cmd, c = self.approve(digest="b" * 64)
        self.assertFalse(evaluate_approval(cmd, c, record(), HASH, set()).accepted)

    def test_tampered_stored_work_order_is_rejected(self):
        cmd, c = self.approve()
        self.assertFalse(evaluate_approval(cmd, c, record(), None, set()).accepted)
        self.assertFalse(evaluate_approval(cmd, c, record(), "c" * 64, set()).accepted)

    def test_stale_revision_is_rejected(self):
        rec = record()
        rec["revisions"].append({"revision": 2, "sha256": "d" * 64, "presented_at": "2026-12-01T09:30:00Z"})
        cmd, c = self.approve(revision=1)
        self.assertIn("latest", evaluate_approval(cmd, c, rec, HASH, set()).reason)

    def test_replay_and_double_approval_are_rejected(self):
        cmd, c = self.approve()
        self.assertIn("replay", evaluate_approval(cmd, c, record(), HASH, {5000}).reason)
        self.assertFalse(evaluate_approval(cmd, c, record("approved"), HASH, set()).accepted)

    def test_approval_before_presentation_is_rejected(self):
        cmd, c = self.approve(created="2026-12-01T08:59:59Z")
        self.assertIn("predates", evaluate_approval(cmd, c, record(), HASH, set()).reason)

    def test_revoked_or_cancelled_work_order_cannot_be_approved(self):
        cmd, c = self.approve()
        self.assertFalse(evaluate_approval(cmd, c, record("cancelled"), HASH, set()).accepted)


if __name__ == "__main__":
    unittest.main()
