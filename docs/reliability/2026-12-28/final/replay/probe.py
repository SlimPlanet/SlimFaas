"""Instrument copies of the batcher for the diagnostics only."""

from pathlib import Path
import sys
import re

w = Path(__file__).parent
kind = sys.argv[1]
p = Path("src/SlimData/MultiRateAdaptiveBatcher.cs")
s = p.read_text()
s = s.replace(
    "    private sealed record PendingItem(",
    """    internal static long ProbeVisits { get; set; }
    internal static long ProbeTicks { get; set; }
    internal static long ProbeLocks { get; set; }

    private sealed record PendingItem(""",
)
s = s.replace(
    "foreach (PendingItem item in queue)\n        {",
    "foreach (PendingItem item in queue)\n        {\n            ProbeVisits++;",
)


def instrument(match):
    indent = match[1]
    body = match[2]
    return (
        "lock ("
        + match[3]
        + ")\n"
        + indent
        + "{\n"
        + indent
        + "    long probeStart = System.Diagnostics.Stopwatch.GetTimestamp();\n"
        + indent
        + "    try\n"
        + indent
        + "    {\n"
        + body
        + "\n"
        + indent
        + "    }\n"
        + indent
        + "    finally\n"
        + indent
        + "    {\n"
        + indent
        + "        ProbeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - probeStart;\n"
        + indent
        + "        ProbeLocks++;\n"
        + indent
        + "    }\n"
        + indent
        + "}"
    )


s = s.replace(
    "lock (kind.QueueGate)\n            return kind.Queue.TryPeek(out PendingItem? item) ? item : null;",
    "lock (kind.QueueGate)\n        {\n            return kind.Queue.TryPeek(out PendingItem? item) ? item : null;\n        }",
)
# Measure enqueue and drain critical sections, excluding time waiting to acquire.
s = re.sub(
    r"lock \((?=(?:kind|registeredKind)\.QueueGate\)\n( +)\{\n(.*?)\n\1\})(\w+\.QueueGate)\)\n\1\{\n\2\n\1\}",
    instrument,
    s,
    flags=re.S,
)
p.write_text(s)
d = Path("src/SlimData/BatchDeadlines.cs")
if d.exists():
    t = (
        d.read_text()
        .replace(
            "            _values.RemoveAt(_values.Count - 1);",
            """        {
            MultiRateAdaptiveBatcher.ProbeVisits++;
            _values.RemoveAt(_values.Count - 1);
        }""",
        )
        .replace(
            "            _values.RemoveRange(0, _head);",
            "            MultiRateAdaptiveBatcher.ProbeVisits += _values.Count - _head;\n            _values.RemoveRange(0, _head);",
        )
    )
    d.write_text(t)
print(kind, s.count("ProbeTicks +="), s.count("ProbeVisits++"))
for f in ("DeadlineBenchmarks.cs", "PushRunBenchmarks.cs"):
    text = (w / f).read_text()
    text = "\n".join(
        line
        for line in text.splitlines()
        if not line.startswith("using BenchmarkDotNet") and not line.lstrip().startswith("[")
    )
    (Path("probe") / f).write_text(text)
