"""Readiness and job polling in the three-node source demo smoke test."""
import importlib.util
import io
from pathlib import Path
import unittest
import urllib.error
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("native", Path(__file__).with_name("test-native-local.py"))
native = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native)


class NativePollingTests(unittest.TestCase):
    def setUp(self):
        self.now = 0.0
        self.enterContext(patch.object(native.time, "monotonic", side_effect=lambda: self.now))
        self.enterContext(patch.object(native.time, "sleep", side_effect=self.advance))
        self.request = self.enterContext(patch.object(native, "request"))

    def advance(self, seconds):
        self.now += seconds

    def test_broadcast_waits_for_a_complete_view_on_every_gateway(self):
        ready = (200, b'{"NumberReady":2}')
        self.request.side_effect = [ready, (200, b'{"NumberReady":1}'), ready, ready, ready, ready]
        native.wait_for_broadcast_replicas()
        self.assertEqual(self.now, .25)
        self.assertEqual([call.kwargs["base_url"] for call in self.request.call_args_list],
                         [f"http://127.0.0.1:{port}" for port in (30021, 30022, 30023)] * 2)

    def test_missing_replica_fails_before_publication(self):
        self.request.return_value = (200, b'{"NumberReady":1}')
        with self.assertRaisesRegex(TimeoutError, "30022: 1"):
            native.wait_for_broadcast_replicas()
        self.assertEqual(self.now, 90)

    def http_error(self, code):
        error = urllib.error.HTTPError("/job/fibonacci", code, "test response", {}, io.BytesIO())
        self.addCleanup(error.close)
        return error

    def test_reads_same_job_through_election(self):
        unavailable = self.http_error(503)
        self.request.side_effect = [unavailable, (200, b'[{"Id":"other","Status":"Succeeded"}]'),
                                    (200, b'[{"Id":"job-1","Status":"Succeeded"}]')]
        native.wait_for_job("job-1")
        self.assertTrue(unavailable.closed)
        self.assertEqual([call.args for call in self.request.call_args_list], [("/job/fibonacci",)] * 3)

    def test_persistent_unavailability_expires_at_deadline(self):
        self.request.side_effect = [self.http_error(503), self.http_error(503)]
        with self.assertRaisesRegex(TimeoutError, "job-1.*503"):
            native.wait_for_job("job-1", timeout=.25)
        self.assertEqual(self.now, .25)
        self.assertEqual(self.request.call_count, 2)
        self.assertAlmostEqual(self.request.call_args.kwargs["timeout"], .05)

    def test_permanent_http_error_and_failed_job_stop_polling(self):
        self.request.side_effect = self.http_error(403)
        with self.assertRaises(urllib.error.HTTPError):
            native.wait_for_job("job-1")
        self.request.assert_called_once()
        self.request.reset_mock(side_effect=True)
        self.request.return_value = (200, b'[{"Id":"job-1","Status":"Failed"}]')
        with self.assertRaisesRegex(RuntimeError, "Smoke job failed"):
            native.wait_for_job("job-1")
        self.request.assert_called_once()


if __name__ == "__main__":
    unittest.main()
