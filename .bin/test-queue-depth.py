"""Small independent checks for queue-depth sampling and journal integrity."""
import json
from pathlib import Path
import runpy
import sqlite3
import tempfile
import unittest
import uuid

PROFILE = runpy.run_path(str(Path(__file__).with_name("queue_depth.py")))
GUARD = runpy.run_path(str(Path(__file__).with_name("queue_depth_guard.py")))


class DepthTests(unittest.TestCase):
    def test_publications_match_process_generations_and_reject_missing_or_impossible_paths(self):
        def node(pid):
            return {"nodes": [{"pid": pid, "slimdata_snapshot_published_total": 1}]}
        result = {"mode": "E", "full": node(12), "drained": node(15)}
        first = "[node/slimfaas-0] SnapshotPathV1 150 12 10 2 4 1 NoSource Unchanged False False 0 0 0 0 0"
        probe = "[node/slimfaas-0] SnapshotPathV1 200 15 20 3 4 2 FirstProbe FirstLow True True 80000 0 2 0 2"
        read = PROFILE["publications"]
        self.assertEqual(["B", "C"], [r["path"] for r in read([first, probe], result)])
        for rows in ([first], [first, probe, probe], [first, probe.replace("80000 0", "80000 90000")],
                     [first, probe.replace("4 2", "4 1")], [first.replace("slimfaas-0", "slimfaas-2"), probe]):
            with self.assertRaises(ValueError):
                list(read(rows, result))

    def test_io_counters_follow_current_runtime_and_skip_mac_wrapper(self):
        lines = ["[node/slimfaas-0] started pid=11", "[node/slimfaas-1] started pid=12",
                 "[node/slimfaas-0] started pid=31", "[function/x/0] started pid=32"]
        read = PROFILE["node_pids"]
        self.assertEqual({0: 31, 1: 12}, read(lines, "linux"))
        self.assertEqual({}, read(lines, "darwin"))
        self.assertEqual({0: 33}, read(lines + ["[node/slimfaas-0] runtime pid=33"], "darwin"))

    def test_all_replicas_must_be_full_without_reservations(self):
        node = PROFILE["read_metrics"](b'slimdata_state_queue_items 1000000\n'
            b'slimfaas_function_queue_ready_items{function="chaos"} 1000000\n'
            b'slimfaas_function_queue_in_flight_items{function="chaos"} 0\n'
            b'slimfaas_function_queue_retry_pending_items{function="chaos"} 0\n')
        check = PROFILE["at_depth"]
        self.assertTrue(check([node] * 3, 1000000))
        self.assertFalse(check([node] * 2, 1000000))
        for key in node:
            self.assertFalse(check([node, node, node | {key: 1}], 1000000))

    def test_snapshot_path_requires_pid_mode_and_absence_of_clone_attempts(self):
        verify = PROFILE["verify_node"]
        node = {"slimdata_snapshot_mode": 1, "slimdata_process_id": 42}
        node.update({f"slimdata_snapshot_{name}_total": 0 for name in
                     ("clone_attempts", "clones", "block_writers", "written_blocks", "compared_bytes", "reused_bytes")})
        verify(node, "B", 42)
        sequential = node | {"slimdata_snapshot_mode": 3, "slimdata_snapshot_block_writers_total": 1,
                             "slimdata_snapshot_written_blocks_total": 13}
        verify(sequential, "D", 42)
        verify(node | {"slimdata_snapshot_mode": 4, "slimdata_snapshot_clones_total": 1}, "E", 42)
        with self.assertRaises(ValueError):
            verify(sequential, "E", 42)
        for key in ("clone_attempts", "clones", "compared_bytes", "reused_bytes"):
            with self.assertRaises(ValueError):
                verify(sequential | {f"slimdata_snapshot_{key}_total": 1}, "D", 42)
        for key in node:
            with self.assertRaises(ValueError):
                verify(node | {key: 99}, "B", 42)
        with self.assertRaises(ValueError):
            verify(node, "A", 42)

    def test_retry_order_survives_receiver_process_change(self):
        traffic = runpy.run_path(str(Path(__file__).with_name("queue_depth_traffic.py")))["Traffic"]
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            retry = path / "depth-retry"
            retry.mkdir()
            receipt = dict(id="full", event="completed")
            (retry / "receipts-a.jsonl").write_text(json.dumps(receipt | dict(utc=2, status=200)))
            (retry / "receipts-b.jsonl").write_text(json.dumps(receipt | dict(utc=1, status=500)))
            peer = traffic(None, path, [], dict(request=None, wait_until=None))
            self.assertEqual([500, 200], [r["status"] for r in peer.receipts("depth-retry", "full")])

    def test_disk_backed_join(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            accepted = path / "accepted.csv"
            element = str(uuid.uuid4())
            accepted.write_text(f"0,0,202,{element},128,{'11'*32},1\n")
            db = sqlite3.connect(path / "audit")
            try:
                PROFILE["accepted"](db, accepted, 1, 128, False)
                receipt = {"id": "0", "bytes": 128, "sha256": "11"*32, "element_id": element,
                           "status": 200, "function": "chaos"}
                self.assertEqual(1, PROFILE["reconcile"](db, path)["missing"])
                (path / "receipts-a.jsonl").write_text("".join(json.dumps(item) + "\n" for item in
                    [receipt, receipt, receipt | {"bytes": 127}, receipt | {"sha256": "22"*32},
                     receipt | {"id": "3"}, receipt | {"element_id": str(uuid.uuid4())}]))
                self.assertEqual({"missing": 0, "received": 1, "duplicate": 1, "invalid": 4},
                                 PROFILE["reconcile"](db, path))
            finally:
                db.close()

    def test_bad_acceptance_fails_before_release(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "accepted.csv"
            for status, error in ((429, ValueError), (202, sqlite3.IntegrityError)):
                element = str(uuid.uuid4())
                path.write_text("".join(f"{i},{i},{status},{element},128,{'11'*32},1\n" for i in range(2)))
                db = sqlite3.connect(":memory:")
                try:
                    with self.assertRaises(error):
                        PROFILE["accepted"](db, path, 2, 128, False)
                finally:
                    db.close()

    def test_guard_rejects_smallest_volume_inodes_memory_and_swap(self):
        record = {"volumes": {"host": [91_000_000_000, 9000000]}, "memory": {"local": [8_000_000_000, 0]}}
        self.assertIsNone(GUARD["unsafe"](record, record))
        for extra in ({"volumes": record["volumes"] | {"vm": [80_000_000_000, 9000000]}},
                      {"volumes": {"pv": [90_000_000_000, 100]}},
                      {"memory": {"local": [8_000_000_000, 600_000_000]}},
                      {"memory": {"local": [1_000_000_000, 0]}}):
            self.assertIsNotNone(GUARD["unsafe"](record | extra, record))
        self.assertIsNotNone(GUARD["unsafe"](record, record, GUARD["budget"](1000000, 4096, False)))


if __name__ == "__main__":
    unittest.main()
