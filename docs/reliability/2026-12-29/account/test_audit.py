"""Exercise accounting boundaries without running a cluster."""
from copy import deepcopy
from pathlib import Path
import tempfile
import unittest

from audit import entry_counts, intervals, process_delta, read_probe


def replicas():
    return [{8: (10, "apply", 1, 8, 999, ["5", "20", str(leader), "2", "0", "0", "2",
                                         "0", "k5:2|k12:3|a10:1|a9:2|"])}
            for leader in (0, 1, 0)]


class AccountingTests(unittest.TestCase):
    def test_one_mixed_batch_with_three_identical_copies(self):
        copies = replicas()
        summary, groups, sizes, operations = entry_counts(copies, 10, 11)
        self.assertEqual((1, 5, 2, 1, 2, 2), tuple(summary[k] for k in (
            "entries", "operations", "push", "reserve", "reserved_items", "response")))
        self.assertEqual({"push+reserve+response": 1}, groups)
        self.assertEqual(999, sum(sizes.values()))
        self.assertEqual(3, operations["k12"])
        self.assertFalse(entry_counts(copies, 9, 10)[0])

    def test_missing_replica_or_mismatched_term(self):
        copies = replicas()
        copies[2][8][-1][0] = "6"
        with self.assertRaisesRegex(ValueError, "disagreement"):
            entry_counts(copies, 0, 12)
        copies[2].clear()
        with self.assertRaisesRegex(ValueError, "Missing replica"):
            entry_counts(copies, 0, 12)

    def test_duplicate_local_context(self):
        copies = replicas()
        copies[0][8][-1][2] = "1"
        with self.assertRaisesRegex(ValueError, "ambiguous"):
            entry_counts(copies, 0, 12)

    def test_missing_local_context(self):
        copies = replicas()
        copies[1][8][-1][2] = "0"
        with self.assertRaisesRegex(ValueError, "ambiguous"):
            entry_counts(copies, 0, 12)

    def test_index_gap_on_all_nodes(self):
        copies = replicas()
        for node in copies:
            node[10] = (*node[8][:3], 10, *node[8][4:])
        with self.assertRaisesRegex(ValueError, "Nonconsecutive"):
            entry_counts(copies, 0, 12)

    def test_missing_admission_kind(self):
        copies = replicas()
        for replica in copies:
            replica[8][-1][-1] = "k12:1|"
        with self.assertRaisesRegex(ValueError, "Admission gap"):
            entry_counts(copies, 0, 12)

    def test_duplicate_or_sequence_gap(self):
        for slot in (4, 5):
            copies = replicas()
            for replica in copies:
                replica[8][-1][slot] = "1"
            with self.assertRaisesRegex(ValueError, "producer"):
                entry_counts(copies, 0, 12)

    def test_node_rusage(self):
        old = dict(start=1, user_s=1, kernel_s=1, pageins=0, wakeups=0, read=0, written=300)
        a = dict(procs={i: ["node", 0] for i in range(3)}, rusage={i: dict(old) for i in range(3)})
        b = deepcopy(a)
        for counters in b["rusage"].values():
            counters["written"] = 400
        self.assertEqual(300, process_delta(a, b)["written"])
        b["rusage"][2]["written"] = 200
        with self.assertRaisesRegex(ValueError, "reset"):
            process_delta(a, b)
        b["rusage"][2]["start"] = 2
        with self.assertRaisesRegex(ValueError, "restart"):
            process_delta(a, b)

    def test_partial_tail_and_snapshot_flush_are_separate(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "node.csv"
            path.write_text("flush,621355968010000000,20000,0,0,\n"
                            "sync,621355968011000000,30000,8,512,\napply,60")
            probe = read_probe(path)
            self.assertEqual(1, probe[-1])
            data = intervals([probe], 0, 2)
            self.assertEqual((2, 3, 512), (data["flush_ms"], data["snapshot_sync_ms"], data["snapshot_bytes"]))

    def test_hardware_measurements_require_positive_counters(self):
        from audit import os_data
        counters = dict(start=1, user_s=1, kernel_s=1, pageins=0, wakeups=0, read=0, written=0,
                        instructions=1, cycles=1, logical_write=0)
        a = dict(procs={i: ["node", 0] for i in range(3)}, observed=1.0,
                 rusage={i: dict(counters) for i in range(3)}, disk={"Bytes (Write)": 0})
        b = deepcopy(a)
        b["observed"] = 4.0
        with self.assertRaisesRegex(ValueError, "Empty hardware"):
            os_data([a, b], 1, 4, True)
        for row in b["rusage"].values():
            row.update(user_s=2, instructions=4_000_000_001, cycles=2_000_000_001)
        data = os_data([a, b], 1, 4, True)
        self.assertEqual((4, 0.5, 2), (data["instructions_billion_s"], data["cycles_per_instruction"],
                                       data["billion_cycles_per_cpu_s"]))
        del b["rusage"][0]["cycles"]
        with self.assertRaisesRegex(ValueError, "unavailable"):
            os_data([a, b], 1, 4, True)


if __name__ == "__main__":
    unittest.main()
