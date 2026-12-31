import unittest
from pathlib import Path
import tempfile
import intake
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


class ReceiptTests(unittest.TestCase):
    def test_refusals_unknowns_and_byte_errors(self):
        def sent(i, code, ident="", retry=""):
            return [str(i), "hot", "0", "0", "1", "2", "0", str(code), ident, retry, "4", "SHA", ""]

        rows = [sent(0, 202, "a"), sent(1, 202, "b"), sent(2, 429, retry="1"), sent(3, 503),
                sent(4, 202, "d"), sent(5, 202, "e"), sent(6, 202), sent(7, 429)]
        def receipt(i, ident, length="4"):
            return [str(i), ident, "1", "2", "3", length, "SHA", "0"]

        counters, delivered = intake.reconcile(rows, {
            "0": [receipt(0, "a"), receipt(0, "a")], "1": [receipt(1, "b", "3")],
            "2": [receipt(2, "c")], "4": [receipt(4, "other")], "3": [receipt(3, "f")]})
        self.assertEqual(len(delivered), 1)
        self.assertEqual(counters["uncertain"], 3)
        for key in ["duplicate", "corrupt", "missing", "wrong_id", "refused", "refused_received", "uncertain_received"]:
            self.assertEqual(counters[key], 1, key)

    def test_direct_and_async_status_are_distinct(self):
        response = ["", "", "", "", "", "", "", "204", "", "", "4", "A"]
        self.assertEqual("accepted", intake.classify(response, True))
        self.assertEqual("uncertain", intake.classify(response, False))


if __name__ == "__main__":
    unittest.main()
