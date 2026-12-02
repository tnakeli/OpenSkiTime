"""Parallel VMs, per-VM proxy profiles and the nightly golden refresh."""

import datetime as dt
import threading
import unittest

from helpers import START, World, make_config, run_git
from ostf.backend import FakeBackend, RunResult
from ostf.config import ConfigError
from ostf.orchestrator import Orchestrator
from ostf.proxy import EgressProxy, ProxyDenied

CONNECT = b"CONNECT api.anthropic.com:443 HTTP/1.1\r\nHost: api.anthropic.com:443"


class ConfigTests(unittest.TestCase):
    def test_pool_defaults_to_the_single_vm(self):
        cfg = make_config(__import__("pathlib").Path("C:/x"))
        self.assertEqual(cfg.vm.pool, (("ostf-agent", "172.31.250.10"),))

    def test_pool_lists_every_vm(self):
        cfg = make_config(__import__("pathlib").Path("C:/x"), vm={
            "names": ["a", "b"], "vm_ips": ["172.31.250.10", "172.31.250.11"]})
        self.assertEqual(cfg.vm.pool, (("a", "172.31.250.10"), ("b", "172.31.250.11")))

    def test_invalid_pools_are_rejected(self):
        home = __import__("pathlib").Path("C:/x")
        for vm in ({"names": ["a", "b"], "vm_ips": ["172.31.250.10"]},
                   {"names": ["a", "a"], "vm_ips": ["172.31.250.10", "172.31.250.11"]},
                   {"names": ["a"], "vm_ips": ["172.31.250.1"]},
                   {"names": ["a b"], "vm_ips": ["172.31.250.10"]},
                   {"refresh_hour": 25}):
            with self.subTest(vm=vm), self.assertRaises(ConfigError):
                make_config(home, vm=vm)


class ProxyClientTests(unittest.TestCase):
    def setUp(self):
        self.proxy = EgressProxy("127.0.0.1", 0, resolver=lambda *a, **k: [(0, 0, 0, "", ("1.2.3.4", 443))],
                                 address_check=lambda a: True)

    def test_each_vm_has_its_own_profile(self):
        self.proxy.set_profile("llm-claude", ["api.anthropic.com"], client="172.31.250.10")
        self.proxy.set_profile("none", (), client="172.31.250.11")
        self.assertEqual(self.proxy.decide(CONNECT, "172.31.250.10")[0], "api.anthropic.com")
        with self.assertRaises(ProxyDenied):
            self.proxy.decide(CONNECT, "172.31.250.11")

    def test_an_unknown_client_gets_the_default_none_profile(self):
        self.proxy.set_profile("llm-claude", ["api.anthropic.com"], client="172.31.250.10")
        with self.assertRaises(ProxyDenied):
            self.proxy.decide(CONNECT, "172.31.250.99")

    def test_the_default_profile_still_serves_a_single_vm(self):
        self.proxy.set_profile("llm-claude", ["api.anthropic.com"])
        self.assertEqual(self.proxy.decide(CONNECT, "172.31.250.10")[0], "api.anthropic.com")

    def test_a_change_for_one_vm_does_not_invalidate_another(self):
        self.proxy.set_profile("llm-claude", ["api.anthropic.com"], client="a")
        self.proxy.set_profile("llm-claude", ["api.anthropic.com"], client="b")
        with self.proxy._lock:
            before = self.proxy._generation("a")
        self.proxy.set_profile("none", (), client="b")
        with self.proxy._lock:
            self.assertEqual(self.proxy._generation("a"), before)
        self.proxy.set_profile("none", ())
        with self.proxy._lock:
            self.assertNotEqual(self.proxy._generation("a"), before)


class RecordingProxy:
    def __init__(self):
        self.calls = []

    def set_profile(self, name, hosts, client=None):
        self.calls.append((name, client))


class PoolBackend(FakeBackend):
    """Three slots; runs of the given roles block until released, so overlap is observable."""

    def __init__(self, script, blocking=("develop",)):
        super().__init__(script)
        self.pool = (("vm-a", "10.0.0.10"), ("vm-b", "10.0.0.11"), ("vm-c", "10.0.0.12"))
        self.ready_slots = [0, 1, 2]
        self.blocking = blocking
        self.release = threading.Event()
        self.lock = threading.Lock()
        self.active = 0
        self.max_active = 0
        self.slots_used = []
        self.started = threading.Semaphore(0)

    @property
    def slots(self):
        return len(self.pool)

    def address(self, slot):
        return self.pool[slot][1]

    def reset(self, slot=None):
        self.resets += 1

    def run(self, request, cancel, set_profile, slot=0):
        with self.lock:
            self.active += 1
            self.max_active = max(self.max_active, self.active)
            self.slots_used.append(slot)
        self.started.release()
        try:
            if request.role in self.blocking:
                self.release.wait(10)
            return super().run(request, cancel, set_profile)
        finally:
            with self.lock:
                self.active -= 1


class ParallelTests(unittest.TestCase):
    def setUp(self):
        self.w = World()
        self.backend = PoolBackend(World.default_script())
        self.proxy = RecordingProxy()
        self.w.orch = Orchestrator(self.w.cfg, self.w.store, self.w.gh, self.w.git, self.backend,
                                   self.proxy, self.w.audit, self.w.clock, None, self.w.matcher)
        for number in (42, 43):
            self.w.gh.add_issue(number, f"Issue {number}", "text", labels=["needs-triage"])

    def tearDown(self):
        self.backend.release.set()
        self.w.orch.wait_for_workers(10)
        self.w.close()

    def settle(self):
        self.w.orch.wait_for_workers(10)

    def approve_both(self):
        for _ in range(6):
            self.w.tick()
            self.settle()
        for number, wo in ((42, "OST-0042"), (43, "OST-0043")):
            self.assertEqual(self.w.record(wo)["state"], "proposed")
            self.w.approve_latest(number=number, wo=wo)

    def test_two_tasks_develop_at_the_same_time_in_different_vms(self):
        self.approve_both()
        for _ in range(3):
            self.w.tick()
            if sum(1 for r in self.backend.requests if r.role == "develop") >= 2:
                break
        for _ in range(2):
            self.assertTrue(self.backend.started.acquire(timeout=10))
        self.assertEqual(self.backend.active, 2)
        self.assertEqual(self.w.orch.active_runs(), 2)
        self.backend.release.set()
        self.settle()
        self.assertEqual(self.backend.max_active, 2)
        for wo in ("OST-0042", "OST-0043"):
            # With several VMs a policy-valid patch is published first, then checked.
            self.assertEqual(self.w.record(wo)["state"], "publishing")
        develop_slots = {s for s, r in zip(self.backend.slots_used, self.backend.requests) if r.role == "develop"}
        self.assertEqual(len(develop_slots), 2)
        clients = {c for name, c in self.proxy.calls if name.startswith("llm-")}
        self.assertEqual(len(clients), 2)
        self.assertTrue(clients <= {"10.0.0.10", "10.0.0.11", "10.0.0.12"})

    def run_to_checking(self):
        self.approve_both()
        for _ in range(12):
            self.w.tick()
            self.settle()
            if self.w.record()["state"] in ("publishing", "checking"):
                return
        self.fail(f"stuck in {self.w.record()['state']}")

    def test_a_published_change_is_verified_and_reviewed_at_the_same_time(self):
        import time

        self.backend.blocking = ("verify", "review")
        self.backend.release.set()
        self.run_to_checking()  # stops right after the developer's patch
        self.backend.release.clear()
        self.backend.max_active = 0
        deadline = time.monotonic() + 10
        while self.backend.max_active < 2 and time.monotonic() < deadline:
            self.w.tick()
            time.sleep(0.05)
        self.assertEqual(self.w.record()["state"], "checking")
        head = self.w.record()["task"]["head_sha"]
        self.assertGreaterEqual(self.backend.max_active, 2)  # the other task may run too
        busy = set(self.w.orch._busy)
        self.assertTrue({"OST-0042@verify", "OST-0042@review"} <= busy, busy)
        self.backend.release.set()
        self.settle()
        for _ in range(4):
            self.w.tick()
            self.settle()
            if self.w.record()["state"] != "checking":
                break
        record = self.w.record()
        self.assertEqual(record["state"], "awaiting_ci")
        self.assertEqual(record["task"]["check_verify"]["sha"], head)
        self.assertTrue(record["task"]["check_verify"]["passed"])
        self.assertEqual(record["task"]["verified_sha"], head)
        verify = next(r for r in reversed(self.backend.requests)
                      if r.role == "verify" and r.run_id.startswith("ost-0042-"))
        # The whole change since the last verified commit (here the start) is verified on it.
        self.assertEqual(verify.head_sha, record["task"]["base_sha"])
        self.assertIn(b"DuplicateImpulseTests.cs", verify.files["patch.diff"])

    def test_a_failed_verification_returns_the_log_and_the_reviews_together(self):
        from helpers import agent_result, review
        from test_pipeline import verify_json

        from ostf.backend import RunResult

        high = {"severity": "high", "file": "general", "line": 0, "title": "Lost update",
                "failure_scenario": "Two writers race.", "recommendation": "Serialize them."}
        self.backend.release.set()
        self.run_to_checking()
        self.backend.script["verify"] = RunResult("failed", {"verify.json": verify_json(["Broken.Test"])})
        self.backend.script["review"] = agent_result(review("request_changes", [high]))
        self.backend.script["develop"] = RunResult("failed")  # the next round stays in developing
        for _ in range(8):
            self.w.tick()
            self.settle()
            if self.w.record()["state"] == "developing":
                break
        record = self.w.record()
        self.assertEqual(record["state"], "developing")
        self.assertNotIn("verified_sha", record["task"])  # the broken commit is never a baseline
        self.assertIn("Broken.Test", record["task"]["verification_log"])
        self.assertEqual([f["title"] for f in record["task"]["findings"]], ["Lost update"])
        self.assertEqual(record["task"]["verify_failures"], 1)

    def test_a_later_round_is_verified_against_the_last_verified_commit(self):
        from helpers import agent_result, completion, new_file_patch
        from test_pipeline import verify_json

        from ostf.backend import RunResult

        self.backend.release.set()
        self.run_to_checking()
        self.backend.script["verify"] = RunResult("failed", {"verify.json": verify_json(["Broken.Test"])})
        second = new_file_patch("tests/OpenSkiTime.Tests/FixTests.cs", ["public class FixTests {}"])
        patches = iter([RunResult("failed")])
        self.backend.script["develop"] = lambda r: next(patches, None) or agent_result(
            completion(), {"patch.diff": second.encode()})(r)
        for _ in range(12):
            self.w.tick()
            self.settle()
            verifies = [r for r in self.backend.requests if r.role == "verify" and r.run_id.startswith("ost-0042-")]
            if len(verifies) >= 2:
                break
        verifies = [r for r in self.backend.requests if r.role == "verify" and r.run_id.startswith("ost-0042-")]
        self.assertGreaterEqual(len(verifies), 2)
        base = self.w.record()["task"]["base_sha"]
        # Round 2 runs on the start again, with both rounds' changes: the failing first commit is
        # tested as part of the change instead of becoming the baseline.
        self.assertEqual(verifies[1].head_sha, base)
        self.assertIn(b"DuplicateImpulseTests.cs", verifies[1].files["patch.diff"])
        self.assertIn(b"FixTests.cs", verifies[1].files["patch.diff"])

    def test_a_task_on_the_parallel_check_stays_on_it_with_one_vm(self):
        from helpers import World

        w = World()
        try:
            w.gh.add_issue(42, "x", "y", labels=["needs-triage"])
            self.assertEqual(w.run_until("proposed"), "proposed")
            w.approve_latest()
            w.tick()
            record = w.record()
            record["task"]["parallel_check"] = True  # it published an unverified commit before
            w.store.save_record(record)
            self.assertFalse(w.orch.parallel)
            for _ in range(6):
                w.tick()
                if w.record()["state"] in ("publishing", "checking", "verifying"):
                    break
            self.assertIn(w.record()["state"], ("publishing", "checking"))
        finally:
            w.close()

    def test_the_second_half_starts_on_a_later_tick(self):
        import time

        self.backend.release.set()
        self.run_to_checking()  # the patch waits for publication
        self.settle()
        self.backend.blocking = ("verify", "review")
        self.backend.release.clear()
        # One free VM: only the verification half starts.
        self.backend.ready_slots = [0]
        self.w.tick()
        deadline = time.monotonic() + 5
        while "OST-0042@verify" not in self.w.orch._busy and time.monotonic() < deadline:
            time.sleep(0.02)
        self.assertEqual(self.w.record()["state"], "checking")
        self.assertIn("OST-0042@verify", self.w.orch._busy)
        self.assertNotIn("OST-0042@review", self.w.orch._busy)
        # More VMs free up while it runs: the review starts on the next tick.
        self.backend.ready_slots = [0, 1, 2]
        self.w.tick()
        deadline = time.monotonic() + 5
        while "OST-0042@review" not in self.w.orch._busy and time.monotonic() < deadline:
            time.sleep(0.02)
        self.assertIn("OST-0042@review", self.w.orch._busy)
        self.backend.release.set()

    def test_a_busy_record_is_left_alone_by_the_tick(self):
        self.approve_both()
        self.w.tick()  # start(): branches and draft PRs
        self.w.tick()  # develop runs start and block
        self.assertTrue(self.backend.started.acquire(timeout=10))
        busy = set(self.w.orch._busy)
        self.assertTrue(busy)
        before = {wo: self.w.record(wo)["state"] for wo in busy}
        self.w.tick()
        self.assertEqual({wo: self.w.record(wo)["state"] for wo in busy}, before)
        self.backend.release.set()

    def test_a_refreshable_login_runs_in_one_vm_at_a_time(self):
        cfg = make_config(self.w.root / "home", families={
            "claude": {"enabled": True, "roles": ["develop", "triage"]},
            "codex": {"enabled": True, "roles": ["develop", "review", "triage"],
                      "credential_files": ["auth.json"]},
            "gemini": {"enabled": True, "roles": ["review", "triage"]}})
        orch = Orchestrator(cfg, self.w.store, self.w.gh, self.w.git, self.backend, None,
                            self.w.audit, self.w.clock, None, self.w.matcher)
        self.assertTrue(orch.family_ready("codex", "review"))
        orch._running_families["codex"] = 1
        self.assertFalse(orch.family_ready("codex", "review"))
        self.assertTrue(orch.family_ready("codex", "review", ignore_busy=True))
        orch._running_families["claude"] = 1
        self.assertTrue(orch.family_ready("claude", "develop"))  # a token login is shared safely

    def test_running_jobs_count_against_the_daily_budgets(self):
        cfg = make_config(self.w.root / "home", daily_runs_total=2)
        orch = Orchestrator(cfg, self.w.store, self.w.gh, self.w.git, self.backend, None,
                            self.w.audit, self.w.clock, None, self.w.matcher)
        orch._running_roles = {"verify": 1}
        self.assertTrue(orch.family_ready("claude", "triage"))
        orch._running_roles = {"verify": 1, "triage": 1}
        self.assertFalse(orch.family_ready("claude", "triage"))
        orch._running_roles = {}
        cfg = make_config(self.w.root / "home", families={
            "claude": {"enabled": True, "roles": ["develop", "triage"], "daily_runs": 1}})
        orch = Orchestrator(cfg, self.w.store, self.w.gh, self.w.git, self.backend, None,
                            self.w.audit, self.w.clock, None, self.w.matcher)
        orch._running_families = {"claude": 1}
        self.assertFalse(orch.family_ready("claude", "develop"))

    def test_an_unavailable_vm_does_not_hold_up_the_nightly_refresh(self):
        self.backend.ready_slots = [0, 1]
        self.backend.blocking = ()
        self.backend.script["refresh"] = RunResult("ok")
        cfg = make_config(self.w.root / "home", vm={"refresh_hour": START.astimezone().hour})
        orch = Orchestrator(cfg, self.w.store, self.w.gh, self.w.git, self.backend, self.proxy,
                            self.w.audit, self.w.clock, None, self.w.matcher)
        self.w.orch = orch
        self.backend.available = lambda: (True, "2 of 3 ready")
        orch.tick()
        orch.wait_for_workers(10)
        refreshed = sorted(s for s, r in zip(self.backend.slots_used, self.backend.requests) if r.role == "refresh")
        self.assertEqual(refreshed, [0, 1])
        self.assertFalse(orch.golden_refresh_due())
        self.assertNotEqual(orch.tick(), "busy")


class GoldenRefreshTests(unittest.TestCase):
    def setUp(self):
        hour = START.astimezone().hour
        self.w = World(vm={"refresh_hour": hour})
        self.w.backend.script["refresh"] = RunResult("ok", detail="golden checkpoint refreshed")

    def tearDown(self):
        self.w.close()

    def refreshes(self):
        return [r for r in self.w.backend.requests if r.role == "refresh"]

    def test_the_golden_checkpoint_is_rebuilt_once_a_night_on_master(self):
        self.assertEqual(self.w.tick(), "golden refresh")
        [request] = self.refreshes()
        master = run_git(self.w.root / "seed", "rev-parse", "HEAD").strip()
        self.assertEqual(request.head_sha, master)
        self.assertEqual(request.phases, (("restore", "restore"), ("build", "none")))
        self.assertIsNone(request.family)
        golden = self.w.store.load_global()["golden"]["ostf-agent"]
        self.assertEqual((golden["sha"], golden["status"]), (master, "ok"))
        self.w.tick()
        self.assertEqual(len(self.refreshes()), 1)

    def test_an_unchanged_master_is_not_rebuilt_the_next_night(self):
        self.w.tick()
        self.w.clock.advance(24 * 3600)
        self.w.tick()
        self.assertEqual(len(self.refreshes()), 1)

    def test_a_failed_refresh_waits_for_the_next_night(self):
        self.w.backend.script["refresh"] = RunResult("failed", detail="build failed")
        self.w.tick()
        self.w.tick()
        self.assertEqual(len(self.refreshes()), 1)
        golden = self.w.store.load_global()["golden"]["ostf-agent"]
        self.assertEqual(golden["status"], "failed")
        self.assertIsNone(golden["sha"])
        self.w.clock.advance(24 * 3600)
        self.w.tick()
        self.assertEqual(len(self.refreshes()), 2)

    def test_no_refresh_outside_the_night_window(self):
        self.w.clock.advance(6 * 3600)
        self.w.tick()
        self.assertEqual(self.refreshes(), [])


if __name__ == "__main__":
    unittest.main()
