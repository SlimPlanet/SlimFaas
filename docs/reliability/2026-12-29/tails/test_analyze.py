"""Synthetic timelines for the C64 diagnostic. Run with python3 -B test_analyze.py."""
import gzip
import json
import tempfile
import unittest
from pathlib import Path

from analyze import MS, backlog, decompose, join, measurements, read_nodes, summarize


def timeline(previous=6, window=11):
    times = (0, 1, 2, previous, 7, 8, 9, window, 12, 13, 17, 18, 19, 20, 21, 22)
    return decompose(23, *(int(x * MS) for x in times))


class TimingTests(unittest.TestCase):
    def test_waits_split_without_double_counting(self):
        stages = timeline()
        self.assertEqual((4, 1), (stages["previous"], stages["local"]))
        self.assertEqual((2, 1), (stages["leader_queue"], stages["coalesce"]))
        self.assertEqual((4, 1, 1), (stages["raft"], stages["apply"], stages["driver"]))
        self.assertEqual(23, sum(stages.values()))

    def test_late_join_does_not_inherit_the_full_window(self):
        stages = timeline(previous=1, window=8)
        self.assertEqual((0, 5), (stages["previous"], stages["local"]))
        self.assertEqual((0, 3), (stages["leader_queue"], stages["coalesce"]))
        self.assertEqual(23, sum(stages.values()))

    def test_equal_timestamps_are_one_committed_view(self):
        rows = [dict(committed=a, reserved=b, same=a == b, reserve=b - a)
                for a, b in [(1, 4), (2, 2), (3, 5), (4, 5)]]
        pending = backlog(rows)
        self.assertEqual(2, pending["peak_pending"])
        self.assertEqual(1.5, pending["mean_pending"])
        self.assertEqual(1, pending["same_entry"])

    def test_storage_and_incomplete_shutdown(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "node.csv"
            path.write_text("clock,1000000000\nscheduled,41,1,0,\n"
                            "synced,41,10,0,2,4,100\nbarrier,42,12,0,6\nmember,abc")
            cycles = []
            read_nodes([path], 11, cycles)
            self.assertEqual((6, 12, 100), (cycles[0]["waiting"], cycles[0]["finished"], cycles[0]["size"]))
            with self.assertRaises(ValueError):
                read_nodes([path], 13, [])

    def test_journal_excludes_warmup_and_rejects_mismatched_response(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "requests").mkdir()
            journal = root / "requests/requests-test.jsonl"
            run = dict(Mode="async", PayloadBytes=4096, Concurrency=64, Repetition=1,
                       Completed=1, Failed=0, AsyncMissing=0, AsyncDuplicates=0,
                       AsyncDelivery=dict(UniqueCount=1), P99Milliseconds=20)
            (root / "results.json").write_text(json.dumps(dict(LatencyRuns=[run])))
            with gzip.open(root / "latency-samples.csv.gz", "wt") as stream:
                stream.write("mode,success,request_id,latency_ms\nasync,true,measured,20\n")
            post = dict(Id="measured", Uri="/async-function/benchmark-latency/echo",
                        BodyBytes=4096, Sha256="test", Stage="intent", Writer="driver",
                        Exchange="7", MonotonicFrequency=1000000000, MonotonicTimestamp=1)
            response = dict(post, Stage="response-headers", Status=202, QueueElementId="queue",
                            MonotonicTimestamp=10000001)
            for exchange in ("7", "8"):
                journal.write_text("".join(json.dumps(row) + "\n" for row in
                                   (dict(post, Id="warmup"), post, dict(response, Exchange=exchange))))
                if exchange == "7":
                    self.assertEqual((20, {"queue": (20, 1, 10000001)}), measurements(root))
                else:
                    with self.assertRaises(ValueError):
                        measurements(root)

    def test_bad_order_is_an_error(self):
        with self.assertRaises(ValueError):
            timeline(previous=8)

    def test_shared_entry_and_earlier_replication(self):
        lines = [
            ("batch", "old", 0, "generation,producer,1,1,0,1,0"),
            ("applied", "old", 5, "1000000,4000000,41,1,False,False"),
            ("validated", "old", 6, ""),
            ("batch", "batch1", 7, "generation,producer,2,3,2,1,0"),
            ("send", "batch1", 8, ""),
            ("ready", "batch1", 12, "9000000,11000000,1,10000"),
            ("snapshot", "-", 14, ""),
            ("persisted", "-", 16, ""),
            ("applied", "batch1", 18, "13000000,17000000,42,1,False,False"),
            ("returned", "batch1", 19, ""),
            ("validated", "batch1", 20, ""),
        ]
        for key in ("first", "second"):
            lines.extend([("ingress", key, 1, ""), ("queued", key, 2, ""),
                          ("member", key, 7, "batch1"), ("reserved", key, 18, "batch1"),
                          ("accepted", key, 21, "")])
        requests = {k: (23, 0, 22000000) for k in ("first", "second")}
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "node.csv"
            path.write_text("clock,1000000000\n" + "".join(
                f"{stage},{key},{int(t * MS)},0,{extra}\n" for stage, key, t, extra in lines))
            trace = read_nodes([path])
            result = summarize(list(join(requests, *trace)), {})
            self.assertEqual((2, 1, 2), (result["n"], result["entries"], result["max_shared"]))
            self.assertEqual((2, 2, 2), (result["earlier_raft"], result["same_entry"], result["leader_snapshots"]))
            with self.assertRaises(KeyError):
                list(join({"missing": (23, 0, 22000000)}, *trace))
            with path.open("a") as stream:
                stream.write("queued,first,2000000,0,\n")
            with self.assertRaises(ValueError):
                read_nodes([path])


if __name__ == "__main__":
    unittest.main()
