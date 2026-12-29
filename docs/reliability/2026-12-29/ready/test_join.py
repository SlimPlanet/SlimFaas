import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from join import Producer, measure
from transition import at, boundary, snapshot


def event(kind, fields, count=1, size=0):
    return (5, kind, 0, count, size, fields.split(","))


def producer():
    return [
        event("drain", "10,0,9:5|", size=210),
        event("sealed", "one,12,14,1000000000,1", size=200),
        event("ack", "one,30"),
        event("drain", "40,0,11:5|13:12|25:5|", 3, 500),
        event("sealed", "two,41,44,1000000000,3", 2, 490),
        event("ack", "two,55", 2),
    ]


def sample():
    events = producer()
    events.insert(2, event("select", "15,27,1,1,0,one", size=200))
    return [(events if i == 0 else [], {22: event("apply", f"2,20,{int(i == 0)},1,0,0,0,0,k5:1|,one")}, 0)
            for i in range(3)]


class JoinTests(unittest.TestCase):
    def test_selects_exporter_refresh_with_the_benchmark_counter(self):
        readings = [(1, [{"slimdata_command_batch_raft_total": 5}] * 3),
                    (3, [{"slimdata_command_batch_raft_total": 6}] * 3)]
        self.assertEqual(boundary(readings, 18, 1.1)[0], 3)
        with self.assertRaisesRegex(ValueError, "Missing matching"):
            boundary(readings, 19, 1.1)
        with self.assertRaisesRegex(ValueError, "Missing matching"):
            boundary(readings, 18, 10)
        with self.assertRaisesRegex(ValueError, "stale sample"):
            at(readings, 5)

    def test_snapshot_trigger_and_heap_labels(self):
        raw = ('slimdata_snapshot_last_trigger{cause="entries"} 1\n'
               'slimdata_snapshot_last_trigger{cause="bytes"} 0\n'
               'gc_size{gc_heap_generation="loh"} 200\n'
               'gc_size{gc_heap_generation="gen0"} 300\n')
        self.assertEqual(snapshot(raw), {"trigger": "entries", "gc_size": 200})
        with self.assertRaisesRegex(ValueError, "Ambiguous trigger"):
            snapshot(raw.replace('bytes"} 0', 'bytes"} 1'))

    def test_arrivals_before_serialization_and_while_blocked(self):
        p = Producer(producer())
        self.assertEqual(p.pending(15)[1:], ([5, 12], True))
        self.assertEqual(p.pending(27)[1:], ([5, 12, 5], True))
        self.assertEqual(p.pending(30)[1:], ([5, 12, 5], False))
        self.assertEqual(p.pending(40)[1:], ([], False))
        row = measure(sample(), 4, 6)
        self.assertEqual((row["late"], row["late_push"], row["through_send"]), (1, 1, 2))
        self.assertEqual((row["open_multiple"], row["close_multiple"], row["close_blocked"]), (0, 1, 2))

    def test_unmatched_replica(self):
        probes = sample()
        probes[1][1][22][5][-1] = "two"
        with self.assertRaisesRegex(ValueError, "Replica disagreement"):
            measure(probes, 4, 6)

    def test_idle_local_producer_with_two_pending_pushes(self):
        probes = sample()
        # Node 1 supplies the request. Node 0 has a separate pending FIFO.
        probes[1][0].extend(item for item in probes[0][0] if item[1] != "select")
        probes[0][0][:] = [probes[0][0][2], event("drain", "42,0,9:5|14:5|", 2, 410),
                           event("sealed", "later,43,44,1000000000,2", size=400),
                           event("ack", "later,49")]
        row = measure(probes, 4, 6)
        self.assertEqual((row["local_miss"], row["local_multi"], row["local_miss_pushes"]), (1, 1, 2))
        self.assertEqual((row["remote_miss"], row["open_pushes"], row["open_blocked"]), (0, 3, 1))

    def test_incomplete_or_reused_request(self):
        for index in (1, 2):
            events = producer()
            del events[index]
            with self.assertRaises(ValueError):
                Producer(events)
        probes = sample()
        probes[0][0].append(probes[0][0][2])
        with self.assertRaisesRegex(ValueError, "Repeated leader"):
            measure(probes, 4, 6)

    def test_capacity_limit_invalidates_fifo_estimate(self):
        events = producer()
        events[3][5][1] = "2"
        with self.assertRaisesRegex(ValueError, "Incomplete drain"):
            Producer(events).pending(25)


if __name__ == "__main__":
    unittest.main()
