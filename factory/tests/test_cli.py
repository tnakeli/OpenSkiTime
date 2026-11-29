import hashlib
import json
import tempfile
import unittest
from pathlib import Path

import helpers  # noqa: F401  (puts the factory package on sys.path)
import factory


class DeployManifestTests(unittest.TestCase):
    def make_app(self, root: Path) -> Path:
        app = root / "app"
        (app / "ostf").mkdir(parents=True)
        (app / "factory.py").write_text("print('x')\n")
        (app / "ostf" / "a.py").write_text("A = 1\n")
        files = {p.relative_to(app).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                 for p in app.rglob("*") if p.is_file()}
        (app / "manifest.json").write_text(json.dumps({"commit": "x", "files": files}))
        return app

    def test_unmodified_deployment_passes(self):
        with tempfile.TemporaryDirectory() as tmp:
            self.assertEqual(factory.manifest_problems(self.make_app(Path(tmp))), [])

    def test_modified_missing_or_added_files_are_detected(self):
        with tempfile.TemporaryDirectory() as tmp:
            app = self.make_app(Path(tmp))
            (app / "ostf" / "a.py").write_text("A = 2\n")
            (app / "ostf" / "planted.py").write_text("import os\n")
            (app / "factory.py").unlink()
            problems = factory.manifest_problems(app)
            self.assertTrue(any("modified ostf/a.py" in p for p in problems))
            self.assertTrue(any("unexpected file ostf/planted.py" in p for p in problems))
            self.assertTrue(any("missing factory.py" in p for p in problems))

    def test_repository_checkout_is_not_a_deployment(self):
        self.assertTrue(factory.manifest_problems(Path(factory.__file__).parent))

    def test_live_start_refuses_an_unverified_copy(self):
        with tempfile.TemporaryDirectory() as tmp:
            config = Path(tmp) / "config.toml"
            config.write_text(
                f'repo = "o/r"\nmaintainer_ids = [1]\nhome = \'{tmp}\'\n'
                'git_author_name = "f"\ngit_author_email = "f@example.invalid"\n')
            self.assertEqual(factory.main(["--config", str(config), "start"]), 2)


if __name__ == "__main__":
    unittest.main()
