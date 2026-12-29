"""Synthetic worker timings, identities, overlap and scheduling failures."""
import tempfile
import unittest
from pathlib import Path

from measure import MS, path_for, prefixes, pressure, schedule


def event(t, *info):
    return int(t * MS), 0, "leader", list(info)


def fixture():
    return {
        "msg": dict(member=event(2, "p"), reserved=event(5, "r", "pop", "0"),
                    transport=event(8), done=event(9, "204", "0", "7"),
                    collected=event(11, "0", "1"), response=event(12, "ack"),
                    released=event(18, "0", "7")),
        "p": dict(applied=event(3, "0", "0", "4", "1", "False", "False")),
        "pop": dict(submitted=event(3, "8"), pop=event(4, "r")),
        "r": dict(applied=event(5, "0", "0", "5", "1", "False", "False"), validated=event(6)),
        "ack": dict(admission=event(13, "a"), settled=event(16, "a", "True", "msg")),
        "a": dict(applied=event(16, "0", "0", "6", "1", "False", "False"), validated=event(17))
    }


class Timings(unittest.TestCase):
    def test_confirmed_release(self):
        row = path_for(fixture(), "msg", (4, 0, 4 * MS), True)
        self.assertEqual(2, row["reserve"])
        self.assertEqual(11, row["durable"])
        self.assertEqual(13, row["held"])
        self.assertEqual(9, row["done_to_release"])
        self.assertEqual(row["held"], sum(row[k] for k in (
            "dispatch", "transport", "collect", "build", "batch_wait", "replicate", "confirm", "remove")))

    def test_partial_gateway_requires_a_gap_in_the_request_window(self):
        events = fixture()
        del events["msg"]["member"]
        request = (4, 0, 4 * MS)
        for last in (None, 5 * MS):
            with self.assertRaises(ValueError):
                path_for(events, "msg", request, True, last)
        row = path_for(events, "msg", request, True, 3 * MS)
        self.assertIsNone(row["reserve"])
        self.assertEqual(13, row["held"])

    def test_identity_conflict_or_early_release(self):
        for stage, key, value in [
            ("ack", "settled", event(16, "a", "False", "msg")),
            ("ack", "settled", event(16, "a", "True", "other")),
            ("msg", "released", event(18, "0", "8")),
            ("msg", "released", event(16, "0", "7")),
            ("a", "applied", event(16, "0", "0", "6", "2", "False", "False")),
            ("msg", "done", event(9, "204", "1", "7"))]:
            with self.subTest(stage=stage, key=key):
                events = fixture()
                events[stage][key] = value
                with self.assertRaises(ValueError):
                    path_for(events, "msg", (4, 0, 4 * MS), True)

    def test_union_of_callback_intervals_and_shared_pop(self):
        first = dict(committed=1, reserved=1, settled=6, collected=3, released=7,
                     pop_op="a", submitted=0, validated=2)
        second = dict(first, settled=5, collected=2, released=7)
        third = dict(committed=2, reserved=10, settled=14, collected=12, released=15,
                     pop_op="b", submitted=7, validated=11)
        rows = [first, second, third]
        result = pressure(rows, 2)
        self.assertEqual(2, result["peak_running"])
        self.assertEqual(37.5, result["pending_full_pct"])
        self.assertEqual(62.5, result["pending_response_pct"])
        self.assertEqual(37.5, result["pending_pop_pct"])
        with self.assertRaises(ValueError):
            pressure(rows, 1)

    def test_two_groups_in_one_drain(self):
        rows = [dict(remaining=129, ordinal=i, done=1, collected=2, accepted=4, released=5,
                     collect=1, done_to_release=4) for i in range(129)]
        self.assertEqual(0, prefixes(rows)["splits"])
        rows[-1].update(remaining=1, ordinal=0, collected=6, accepted=7, released=8,
                        collect=5, done_to_release=7)
        result = prefixes(rows)
        self.assertEqual(1, result["splits"])
        self.assertEqual(1, result["tail_count"])
        self.assertEqual(5, result["tail_collect"])
        rows[0]["accepted"] = 6
        with self.assertRaises(ValueError):
            prefixes(rows)
        with self.assertRaises(ValueError):
            prefixes(rows[:-1])

    def test_same_total_does_not_hide_schedule_lag(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "workload.log").write_text("SlotSchedule 1 12 0 1000000000\n")
            ids = {i: f"{i:08}id" for i in range(12)}
            reqs = {i: (1, i * 10**9, i * 10**9 + MS) for i in ids}
            reqs[7] = reqs[8]
            stats = schedule(root, reqs, ids)
            self.assertEqual(1000, stats["late_max"])
            self.assertEqual(0, stats["min_interior_s"])
            ids[5] = ids[7]
            with self.assertRaises(ValueError):
                schedule(root, reqs, ids)


if __name__ == "__main__":
    unittest.main()
