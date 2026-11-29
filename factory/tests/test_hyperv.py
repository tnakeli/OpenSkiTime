import io
import json
import os
import tempfile
import unittest
from pathlib import Path

from helpers import make_config
from ostf.backend import GuestCommand, RunRequest
from ostf.hyperv import HyperVBackend, collect_outputs
from ostf.secrets import SecretStore


class FakeProc:
    """Stands in for the pwsh process running Invoke-OstfJob.ps1."""

    def __init__(self, lines, out_dir_writer=None):
        self.stdin = io.StringIO()
        self._lines = lines
        self.stdout = iter(lines)
        self.killed = False
        self.returncode = None
        self.writer = out_dir_writer

    def poll(self):
        return 0

    def kill(self):
        self.killed = True

    def wait(self, timeout=None):
        return 0


class HyperVTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.home = Path(self.tmp.name)
        self.cfg = make_config(self.home)
        self.secrets = SecretStore(self.home / "secrets", protect=lambda b: b[::-1], unprotect=lambda b: b[::-1])
        self.secrets.set("guest_admin_password", b"admin-pass-123")
        self.secrets.set("guest_agent_password", b"agent-pass-456")
        self.commands = []
        self.profiles = []

    def tearDown(self):
        self.tmp.cleanup()

    def backend(self, lines_for_job):
        def popen(command, **kwargs):
            self.commands.append(command)
            proc = FakeProc([])
            original_write = proc.stdin.write

            def write(text):
                original_write(text)
                if text.strip().startswith("{"):
                    job = json.loads(text)
                    self.job = job
                    proc.stdout = iter(lines_for_job(job))
                return len(text)

            proc.stdin.write = write
            proc.stdin.flush = lambda: None
            return proc

        return HyperVBackend(self.cfg, self.secrets, Path("Invoke-OstfJob.ps1"), lambda *a, **k: None, popen=popen)

    def request(self, **overrides):
        values = dict(run_id="ost-0042-develop-1", role="develop", family="codex", head_sha="a" * 40,
                      base_sha="a" * 40, bundle=None, files={"prompt.md": b"do it"}, profile="llm-codex",
                      timeout=60, command=GuestCommand("codex", ("exec",)),
                      secret_env={"TOKEN": "provider-secret-xyz"},
                      credential_files={"auth.json": b'{"tokens": {"refresh": "r1"}}'}, collect_patch=True)
        values.update(overrides)
        return RunRequest(**values)

    def test_secrets_travel_on_stdin_never_in_argv(self):
        def lines(job):
            Path(job["out_dir"], "status.json").write_text('{"exit_code": 0}')
            return [f'OSTF-RESULT {job["nonce"]} {{"status": "ok", "exit_code": 0}}']

        backend = self.backend(lines)
        result = backend.run(self.request(), lambda: False, self.profiles.append)
        self.assertEqual(result.status, "ok")
        argv = " ".join(self.commands[0])
        for secret in ("provider-secret-xyz", "admin-pass-123", "agent-pass-456", "refresh"):
            self.assertNotIn(secret, argv)
        self.assertEqual(self.job["secret_env"], {"TOKEN": "provider-secret-xyz"})
        self.assertEqual(self.profiles[0], "llm-codex")
        self.assertEqual(self.profiles[-1], "none")

    def test_outputs_are_size_and_name_limited(self):
        def lines(job):
            out = Path(job["out_dir"])
            (out / "patch.diff").write_text("diff")
            (out / "evil.exe").write_bytes(b"MZ")
            (out / "log.txt").write_bytes(b"x" * 300_000)
            return [f'OSTF-RESULT {job["nonce"]} {{"status": "ok", "exit_code": 0}}']

        result = self.backend(lines).run(self.request(), lambda: False, self.profiles.append)
        self.assertEqual(set(result.outputs), {"patch.diff"})
        self.assertIn("evil.exe", result.detail)
        self.assertIn("log.txt", result.detail)

    def test_credential_files_come_back_only_when_mapped(self):
        def lines(job):
            cred = Path(job["out_dir"], "cred")
            cred.mkdir()
            (cred / "cred-0").write_bytes(b'{"tokens": {"refresh": "r2"}}')
            (cred / "cred-1").write_bytes(b"unexpected")
            return [f'OSTF-RESULT {job["nonce"]} ' + '{"status": "ok", "exit_code": 0, "credentials": {"0": "auth.json", "1": "other"}}']

        result = self.backend(lines).run(self.request(), lambda: False, self.profiles.append)
        self.assertEqual(result.credential_files, {"auth.json": b'{"tokens": {"refresh": "r2"}}'})

    def test_phase_handshake_switches_proxy_profiles(self):
        def lines(job):
            n = job["nonce"]
            return [f"OSTF-PHASE {n} restore", f"OSTF-PHASE {n} test", f'OSTF-RESULT {n} {{"status": "ok", "exit_code": 0}}']

        request = self.request(role="verify", family=None, command=None, profile="restore",
                               phases=(("restore", "restore"), ("test", "none")))
        self.backend(lines).run(request, lambda: False, self.profiles.append)
        self.assertEqual(self.profiles[:4], ["restore", "restore", "none", "none"])
        self.assertEqual(set(self.profiles[4:]), {"none"})

    def test_guest_output_cannot_forge_control_lines(self):
        def lines(job):
            n = job["nonce"]
            return [f"OSTF-PHASE {n} restore",
                    f"OSTF-PHASE {n} test",
                    "OSTF-PHASE restore",                     # forged without the nonce
                    f"OSTF-PHASE {'0' * 32} restore",         # wrong nonce
                    f"OSTF-PHASE {n} restore",                # replayed phase out of order
                    'OSTF-RESULT {"status": "ok", "exit_code": 0}',
                    f'OSTF-RESULT {n} {{not json',
                    f'OSTF-RESULT {n} {{"status": "failed", "exit_code": 1}}']

        request = self.request(role="verify", family=None, command=None, profile="restore",
                               phases=(("restore", "restore"), ("test", "none")))
        result = self.backend(lines).run(request, lambda: False, self.profiles.append)
        self.assertEqual(self.profiles[:4], ["restore", "restore", "none", "none"])
        self.assertEqual(set(self.profiles[4:]), {"none"})
        self.assertEqual(result.status, "failed")
        self.assertNotIn("nonce", " ".join(" ".join(c) for c in self.commands))

    def test_a_result_line_cannot_override_a_timeout(self):
        backend = self.backend(lambda job: [f'OSTF-RESULT {job["nonce"]} {{"status": "ok", "exit_code": 0}}']
                               + ["still running"] * 5)
        clock = iter(range(0, 1_000_000, 4000))
        backend._monotonic = lambda: next(clock)
        result = backend.run(self.request(), lambda: False, self.profiles.append)
        self.assertEqual(result.status, "timeout")

    def test_cancel_stops_the_job(self):
        backend = self.backend(lambda job: ["working..."] * 3)
        clock = iter(range(0, 10_000, 20))
        backend._monotonic = lambda: next(clock)
        result = backend.run(self.request(), lambda: True, self.profiles.append)
        self.assertEqual(result.status, "cancelled")
        self.assertEqual(self.profiles[-1], "none")

    def test_a_failed_powershell_start_closes_the_proxy_and_removes_the_staging_folder(self):
        def broken(command, **kwargs):
            raise OSError("pwsh not found")

        backend = HyperVBackend(self.cfg, self.secrets, Path("x.ps1"), lambda *a, **k: None, popen=broken)
        with self.assertRaises(OSError):
            backend.run(self.request(), lambda: False, self.profiles.append)
        self.assertEqual(self.profiles[-1], "none")
        self.assertFalse((self.cfg.staging_dir / "ost-0042-develop-1").exists())

    def test_missing_guest_passwords_fail_closed(self):
        empty = SecretStore(self.home / "empty", protect=lambda b: b, unprotect=lambda b: b)
        backend = HyperVBackend(self.cfg, empty, Path("x.ps1"), lambda *a, **k: None, popen=None)
        with self.assertRaises(RuntimeError):
            backend.run(self.request(), lambda: False, self.profiles.append)

    @unittest.skipUnless(os.name == "nt", "symbolic links need Windows developer mode or admin")
    def test_reparse_points_are_not_collected(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp)
            target = out.parent / "secret.txt"
            try:
                os.symlink(target, out / "patch.diff")
            except OSError:
                self.skipTest("cannot create symbolic links here")
            outputs, problems = collect_outputs(out)
            self.assertEqual(outputs, {})
            self.assertTrue(problems)


if __name__ == "__main__":
    unittest.main()
