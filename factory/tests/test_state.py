import tempfile
import unittest
from pathlib import Path

from helpers import START  # noqa: F401
from ostf.state import InstanceLock, Store, atomic_write_json, read_json


class StateTests(unittest.TestCase):
    def test_atomic_write_replaces_and_leaves_no_temp_files(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "a.json"
            atomic_write_json(path, {"v": 1})
            atomic_write_json(path, {"v": 2})
            self.assertEqual(read_json(path), {"v": 2})
            self.assertEqual([p.name for p in Path(tmp).iterdir()], ["a.json"])

    def test_leftover_temp_file_from_a_crash_is_ignored(self):
        with tempfile.TemporaryDirectory() as tmp:
            store = Store(Path(tmp))
            store.save_record({"work_order": "OST-0001", "state": "proposed"})
            folder = Path(tmp) / "workorders" / "OST-0001"
            (folder / ".record.json.abc.tmp").write_text("{broken")
            self.assertEqual(store.load_record("OST-0001")["state"], "proposed")
            self.assertEqual(len(store.records()), 1)

    def test_single_instance_lock(self):
        with tempfile.TemporaryDirectory() as tmp:
            first, second = InstanceLock(Path(tmp) / "l"), InstanceLock(Path(tmp) / "l")
            self.assertTrue(first.acquire())
            self.assertFalse(second.acquire())
            first.release()
            self.assertTrue(second.acquire())
            second.release()

    def test_invalid_ids_and_artifact_names_are_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            store = Store(Path(tmp))
            with self.assertRaises(ValueError):
                store.load_record("../x")
            with self.assertRaises(ValueError):
                store.artifact_path("OST-0001", "../escape")


if __name__ == "__main__":
    unittest.main()
