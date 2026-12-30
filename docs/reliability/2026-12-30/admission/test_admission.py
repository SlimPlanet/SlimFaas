import unittest
from pathlib import Path
import tempfile
import watch
import vault


class GuardTests(unittest.TestCase):
    def test_floor_is_per_volume(self):
        for a, b in ((19, 50), (50, 23), (24, 24)):
            self.assertEqual("storage reserve", watch.breach(a*watch.GIB, b*watch.GIB, False, 5*watch.GIB))
        self.assertIsNone(watch.breach(26*watch.GIB, 25*watch.GIB, False, 5*watch.GIB))
        self.assertIsNotNone(watch.breach(60*watch.GIB, 55*watch.GIB, True, 5*watch.GIB))

    def test_only_owned_process_tree(self):
        rows = ["6 1 4 0:00 00:01 other", "8 7 4 0:00 00:01 driver", "7 2 4 0:00 00:01 supervisor"]
        self.assertEqual([7, 8], [x[0] for x in watch.descendants(2, rows)])
        with self.assertRaises(ValueError):
            watch.stop_remote("podman", "unrelated", None)

    def test_foreign_archives_rejected(self):
        with tempfile.TemporaryDirectory() as folder:
            with self.assertRaises(ValueError):
                vault.pack(Path(folder))


if __name__ == "__main__":
    unittest.main()
