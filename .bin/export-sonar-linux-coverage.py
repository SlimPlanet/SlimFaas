#!/usr/bin/env python3
"""Import Linux file-cache coverage into the Windows Sonar scan."""

import argparse
from pathlib import Path
import xml.etree.ElementTree as ET


FILE_CACHE_SOURCE = "src/SlimData/ClusterFiles/FileCacheControl.cs"


def export(results, destination):
    lines = {}
    for report in results.rglob("*.xml"):
        for module in ET.parse(report).findall("./modules/module[@name='SlimData.dll']"):
            sources = {source.attrib["id"] for source in module.findall("./source_files/source_file")
                       if ("/" + source.attrib["path"].replace("\\", "/")).endswith("/" + FILE_CACHE_SOURCE)}
            for entry in module.iter("range"):
                if entry.attrib["source_id"] in sources:
                    line = int(entry.attrib["start_line"])
                    lines[line] = lines.get(line, False) or entry.attrib["covered"] in {"yes", "partial"}

    if not any(lines.values()):
        raise ValueError(f"Linux coverage has no executed lines in {FILE_CACHE_SOURCE}")

    coverage = ET.Element("coverage", version="1")
    file = ET.SubElement(coverage, "file", path=FILE_CACHE_SOURCE)
    for line, covered in sorted(lines.items()):
        ET.SubElement(file, "lineToCover", lineNumber=str(line), covered=str(covered).lower())
    destination.parent.mkdir(parents=True, exist_ok=True)
    ET.ElementTree(coverage).write(destination, encoding="utf-8", xml_declaration=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("results", type=Path)
    parser.add_argument("destination", type=Path)
    arguments = parser.parse_args()
    export(arguments.results, arguments.destination)
