#!/usr/bin/env python3
"""Protect runtime/SDK analysis while excluding benchmark and chaos programs."""

import importlib.util
from pathlib import Path
import unittest
import tempfile
import xml.etree.ElementTree as ET


spec = importlib.util.spec_from_file_location("boundary", Path(__file__).with_name("check-sonar-benchmark-boundary.py"))
boundary = importlib.util.module_from_spec(spec)
spec.loader.exec_module(boundary)


class AnalysisBoundaryTests(unittest.TestCase):
    def test_recursive_patterns_include_direct_and_nested_diagnostic_sources(self):
        exclusions = boundary.patterns()
        for path in ("benchmarks/SlimFaas.Benchmarks/Program.cs",
                     "benchmarks/SlimFaas.Benchmarks/Application/BenchmarkRunner.cs",
                     "tests/SlimFaas.Tests/Integration/KubernetesSyncBenchmarkShould.cs",
                     "tools/SlimFaas.MemoryLab/Program.cs",
                     "docs/reliability/2026-11-16/analyze-micro-abba-189.py",
                     "src/SlimFaas/bin/Debug/net11.0/ClientApp/tsconfig.json",
                     ".bin/run-local-disk-chaos.sh", ".bin/slimdata_fault_agent.py"):
            with self.subTest(path=path):
                self.assertTrue(boundary.excluded(path, exclusions))

    def test_typescript_discovery_uses_original_source_configs(self):
        self.assertEqual(3, len(boundary.TSCONFIGS))
        for path in boundary.TSCONFIGS:
            self.assertFalse(boundary.excluded(path, boundary.patterns()))
            self.assertTrue((boundary.ROOT / path).is_file())
            self.assertTrue((boundary.ROOT / path).parent.joinpath("src").is_dir())

    def test_runtime_sdk_release_tools_and_evidence_remain_eligible(self):
        exclusions = boundary.patterns()
        for path in (*boundary.SENTINELS, ".bin/install-local-demo.sh", ".bin/package-local-demo.py",
                     ".bin/test-python-client.py", "docs/reliability/2026-11-16/endurance-summary-189.json",
                     "tests/SlimData.Tests/QueueElementExtensionsTests.cs"):
            with self.subTest(path=path):
                self.assertFalse(boundary.excluded(path, exclusions))

    def test_broad_inventory_cannot_exclude_runtime_or_official_sdk(self):
        for path in boundary.SENTINELS:
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "production/SDK"):
                boundary.inventory([path], ["**/*"])

    def test_scan_scope_reads_utf8_pull_requests_and_pushes(self):
        with tempfile.TemporaryDirectory() as temporary:
            event = Path(temporary) / "event.json"
            environment = {"GITHUB_EVENT_PATH": str(event), "GITHUB_REF_NAME": "main"}
            for encoding in ("utf-8", "utf-8-sig"):
                with self.subTest(encoding=encoding):
                    event.write_text('{"pull_request":{"number":640,"body":"\U0001F427"}}', encoding=encoding)
                    self.assertEqual({"pullRequest": "640"}, boundary.scan_scope(environment))
            event.write_text('{"ref":"refs/heads/main"}', encoding="utf-8")
            self.assertEqual({"branch": "main"}, boundary.scan_scope(environment))

    def test_completed_scan_must_contain_production_and_exclude_benchmark_sources(self):
        boundary.check_indexed(boundary.SENTINELS, boundary.patterns())
        with self.assertRaisesRegex(ValueError, "missing production files"):
            boundary.check_indexed(boundary.SENTINELS[1:], boundary.patterns())
        with self.assertRaisesRegex(ValueError, "excluded files"):
            boundary.check_indexed([*boundary.SENTINELS, ".bin/run-platform-matrix.py"], boundary.patterns())

    def test_mocking_dependency_cannot_hide_production_in_test_classification(self):
        with self.assertRaisesRegex(ValueError, "classified as test"):
            boundary.check_indexed(boundary.SENTINELS, boundary.patterns(), boundary.SENTINELS[1:])

    def test_managed_local_report_counts_distinct_hits_from_runtime_module(self):
        xml = r"""<results><modules><module name="SlimFaas.dll">
          <functions><function><ranges>
            <range source_id="0" start_line="38" covered="yes" />
            <range source_id="0" start_line="38" covered="partial" />
            <range source_id="1" start_line="34" covered="partial" />
            <range source_id="1" start_line="35" covered="no" />
          </ranges></function></functions>
          <source_files>
            <source_file id="0" path="D:\checkout\src\SlimFaas\Program.cs" />
            <source_file id="1" path="/_/src/SlimFaas/Local/LocalSupervisor.cs" />
          </source_files>
        </module></modules></results>"""
        with tempfile.TemporaryDirectory() as temporary:
            report = Path(temporary) / "coverage.xml"
            report.write_text(xml, encoding="utf-8")
            self.assertEqual(dict.fromkeys(boundary.MANAGED_LOCAL_SOURCES, 1),
                             boundary.check_managed_local_coverage(report))

            report.write_text(xml.replace('start_line="34" covered="partial"',
                                          'start_line="34" covered="no"'), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "LocalSupervisor.cs"):
                boundary.check_managed_local_coverage(report)

    def test_managed_local_report_rejects_empty_coverage(self):
        with tempfile.TemporaryDirectory() as temporary:
            report = Path(temporary) / "coverage.xml"
            report.write_text("<results />", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "Program.cs"):
                boundary.check_managed_local_coverage(report)

    def test_submitted_metadata_requires_every_product_and_rejects_test_classification(self):
        projects = ["src/SlimFaas/SlimFaas.csproj", "src/SlimData/SlimData.csproj",
                    "src/SlimFaasMcp/SlimFaasMcp.csproj", "src/SlimFaasKafka/SlimFaasKafka.csproj",
                    "client/dotnet/SlimFaasClient/src/SlimFaasClient/SlimFaasClient.csproj"]
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            for index, project in enumerate(projects):
                directory = root / str(index)
                directory.mkdir()
                document = ET.Element("ProjectInfo", xmlns="http://www.sonarsource.com/msbuild/integration/2015/1")
                for name, value in {"FullPath": str(boundary.ROOT / project),
                                    "ProjectType": "Product", "IsExcluded": "false"}.items():
                    ET.SubElement(document, name).text = value
                ET.ElementTree(document).write(directory / "ProjectInfo.xml")
            self.assertEqual(5, len(boundary.check_projects(root)))
            broken = root / "0/ProjectInfo.xml"
            broken.write_text(broken.read_text().replace("Product", "Test"))
            with self.assertRaisesRegex(ValueError, "classified as test"):
                boundary.check_projects(root)
            broken.unlink()
            with self.assertRaisesRegex(ValueError, "Missing submitted"):
                boundary.check_projects(root)


if __name__ == "__main__":
    unittest.main(verbosity=2)
