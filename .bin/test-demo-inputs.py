"""Regression tests for the demo smoke and film CLI arguments."""
import argparse
from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request

HERE = Path(__file__).resolve().parent
metrics = runpy.run_path(str(HERE / "test-external-metrics-demo.py"))
film_script = HERE.parent / "demo/live-stream-video/film.py"


class DemoInputTests(unittest.TestCase):
    def test_metrics_accepts_http_services_with_optional_path(self):
        for url in ("http://127.0.0.1:8080", "https://demo.example/service", "http://[::1]:9090"):
            self.assertEqual(metrics["http_base"](url + "/"), url)

    def test_metrics_rejects_non_http_or_ambiguous_services(self):
        for url in ("file:///tmp/report", "http://", "https://name@demo.example",
                    "https://demo.example:bad", "https://demo.example/?query", "https://demo.example/#hash"):
            with self.subTest(url=url), self.assertRaises(argparse.ArgumentTypeError):
                metrics["http_base"](url)

    def test_redirect_is_limited_to_the_selected_service(self):
        handler = metrics["SameOriginRedirect"]()
        request = Request("https://demo.example/old")

        def redirect(target):
            return handler.redirect_request(request, None, 302, "Found", {}, target)

        self.assertEqual(redirect("https://demo.example/new").full_url, "https://demo.example/new")
        self.assertEqual(redirect("https://DEMO.example:443/new").host.lower(), "demo.example:443")
        for target in ("https://other.example/new", "http://demo.example/new", "https://demo.example:444/new"):
            with self.subTest(target=target), self.assertRaises(HTTPError) as error:
                redirect(target)
            error.exception.close()

    def test_film_only_runs_the_bundled_commands_for_each_edition(self):
        for edition, editor in (("educational", "render.py"), ("marketing", "marketing/render.py")):
            with self.subTest(edition=edition), patch.object(sys, "argv", [str(film_script), edition]), \
                    patch("subprocess.run") as run:
                runpy.run_path(str(film_script), run_name="__main__")
                self.assertEqual([call.args[0] for call in run.call_args_list], [
                    [sys.executable, film_script.parent / "narrate.py", "--mode", edition],
                    [sys.executable, film_script.parent / editor],
                ])


if __name__ == "__main__":
    unittest.main()
