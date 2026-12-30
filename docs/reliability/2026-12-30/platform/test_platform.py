"""Run with python3 -B -m unittest discover -s docs/reliability/2026-12-30/platform."""
from pathlib import Path
import json
import struct
import tempfile
import unittest

from deliveries import reconcile, stream_tail
from gateway import summarize, utc_ticks
from matrix import config
from rates import schedule
from resident import mappings
from summary import paired
from traffic import classify


class PlatformTests(unittest.TestCase):
    def test_gateway_percentiles_require_coverage_and_sum_per_request(self):
        with tempfile.TemporaryDirectory() as dirname:
            root = Path(dirname)
            (root / "workload").mkdir()
            (root / "probes").mkdir()
            start = "2026-12-30T00:00:00+00:00"
            ev = dict(StartedAtUtc=start, FinishedAtUtc="2026-12-30T00:00:01+00:00")
            run = dict(Mode="sync", Concurrency=1, Repetition=1, Completed=2, Failed=0, Resources={"Evidence": ev})
            (root / "workload/results.json").write_text(json.dumps({"LatencyRuns": [run]}))
            log = root / "probes/gateway-42.csv"
            t = utc_ticks(start) + 10
            log.write_text(f"{t},1,204,10,40,90\n{t+1000},1,204,90,40,10\n")
            out = next(summarize(root))
            self.assertEqual(out["outside_p99_us"], 10)
            self.assertEqual(out["total_p99_us"], 14)
            log.write_text(f"{t},1,204,10,40,90\n{t+1000},1,")
            partial = next(summarize(root))
            self.assertEqual(partial["coverage"], "incomplete")
            self.assertNotIn("outside_p99_us", partial)
            log.write_text(f"{t},2,204,10,40,90\n")
            with self.assertRaises(ValueError):
                next(summarize(root))

    def test_direct_and_sync_are_paired_within_role(self):
        base = dict(platform="macos", campaign="case", block="1", role="1-before", wal_KiB="16", size="4096",
                    c="16", rep="1", http_P50_ms="1", http_P95_ms="2")
        rows = [dict(base, shape="direct", http_s="100", http_P99_ms="9"),
                dict(base, shape="sync", http_s="80", http_P99_ms="8")]
        self.assertEqual(next(paired(rows))["added_http_P99_ms"], -1)
        self.assertEqual(next(paired(rows))["rate_ratio"], .8)

    def test_sse_tail_excludes_chat(self):
        samples = [dict(Route="tour/events", FirstByte=t) for t in (10, 20)]
        samples.append(dict(Route="chat/completions", FirstByte=700))
        self.assertAlmostEqual(stream_tail(samples, "/events"), 19.9)
        samples.append(dict(Route="tour/events", FirstByte=None))
        with self.assertRaises(ValueError):
            stream_tail(samples, "/events")

    def test_unambiguous_receipts(self):
        with tempfile.TemporaryDirectory() as dirname:
            root = Path(dirname)
            (root / "receipts").mkdir()
            worker = root / "receipts/worker.jsonl"
            record = dict(id="request", element_id="queue", function="chaos", sha256="abc", expected_sha256="abc")
            lines = [json.dumps(dict(**record, event=event)) + "\n" for event in ("started", "completed")]
            worker.write_text("".join(lines))
            self.assertEqual(reconcile(root, {"request": "queue"}, "chaos"), [1])
            for attempt in (lines[:1], lines[::-1], lines + lines[1:]):
                worker.write_text("".join(attempt))
                with self.assertRaises(ValueError):
                    reconcile(root, {"request": "queue"}, "chaos")

    def test_matched_binaries_with_explicit_candidate(self):
        with tempfile.TemporaryDirectory() as dirname:
            root = Path(dirname)
            (root / "guard.commit").write_text("a" * 40)
            (root / "image-id").write_text("b" * 64 + " abc\n" + "c" * 64 + " def\n")
            for platform, size in (("macos", 16), ("podman", 4)):
                cfg = config(root, "sample", platform, size, 32, 12, "16", "4096", 60)
                self.assertNotIn("before_settings", cfg)
                self.assertEqual(cfg["after_settings"], {"wal-chunk-bytes": 32768})
                self.assertEqual(cfg["before"], cfg["after"])
                self.assertNotIn("--no-http-journal", cfg["workload_args"])

    def test_schedule(self):
        with tempfile.TemporaryDirectory() as dirname:
            path = Path(dirname) / "test.ticks"
            path.write_bytes(struct.pack("<qqqqqq", 10000000, 11500000, 0, 15000000, 15200000, 0))
            result, bins = schedule(path, {12: 1, 21: 1}, 2, 1, 2)
            self.assertEqual(result["sent_s"], 2)
            self.assertEqual(result["peak_outstanding"], 1)
            self.assertEqual(result["arrivals_by_deadline"], 1)
            self.assertEqual(bins[0]["outstanding"], 1)
            with self.assertRaises(ValueError):
                schedule(path, {}, 2, 1, 1)
            path.write_bytes(struct.pack("<qqq", 0, 0, 0))
            with self.assertRaises(ValueError):
                schedule(path, {}, 1, 1, 0)

    def test_mapping_buckets(self):
        values = mappings(["100-200 rw-s 0 00:01 1 /data/wal/data", "Rss: 12 kB", "Anonymous: 0 kB",
                           "Shared_Dirty: 4 kB", "200-300 rw-p 0 00:00 0", "Rss: 32 kB", "Anonymous: 32 kB"])
        self.assertEqual(values["map_rss"], 44 * 1024)
        self.assertEqual(values["map_wal"], 12 * 1024)
        self.assertEqual(values["wal_dirty"], 4 * 1024)
        self.assertEqual(values["map_anon"], 32 * 1024)

    def test_no_invented_attribution(self):
        self.assertEqual(classify({"heartbeat", "appendRpc"}), "raft")
        self.assertEqual(classify({"batch"}), "producer")
        self.assertEqual(classify({"batch", "heartbeat"}), "mixed")
        self.assertEqual(classify(set()), "unknown")


if __name__ == "__main__":
    unittest.main()
