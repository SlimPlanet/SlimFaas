"""Extend the C64 overlay on a fresh archive of D to measure snapshot I/O."""
import sys
from pathlib import Path

from instrument import overlay


def install(root):
    overlay(root)
    path = root / "src/SlimData/SlimPersistentState.Snapshots.cs"
    source = path.read_text()

    def add(anchor, code, after=False):
        nonlocal source
        if source.count(anchor) != 1:
            raise ValueError(f"Missing or ambiguous snapshot anchor: {anchor}")
        source = source.replace(anchor, anchor + "\n" + code if after else code + "\n" + anchor)

    add("        await EndSnapshottingAsync(commit: true).ConfigureAwait(false);",
        """        long waiting = _snapshottingProcess is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();""")
    add("        if (await ApplyAsync(entry, token).ConfigureAwait(false))",
        '''        if (waiting != 0)
            TailProbe.Mark("barrier", entry.Index.ToString(CultureInfo.InvariantCulture),
                System.Diagnostics.Stopwatch.GetTimestamp(), waiting.ToString(CultureInfo.InvariantCulture));''')
    add("            Task<SnapshotPersistence> task = Task.Run(",
        '''            TailProbe.Mark("scheduled", entry.Index.ToString(CultureInfo.InvariantCulture));''')
    add("        SnapshotPersistence writer = new(SnapshotFile(index, term), 0L);",
        "        long creating = System.Diagnostics.Stopwatch.GetTimestamp();")
    add("            await PersistAsync(writer.Writer, token).ConfigureAwait(false);",
        "            long flushing = System.Diagnostics.Stopwatch.GetTimestamp();", after=True)
    add("            return writer;",
        '''            TailProbe.Mark("synced", index.ToString(CultureInfo.InvariantCulture),
                System.Diagnostics.Stopwatch.GetTimestamp(),
                FormattableString.Invariant($"{creating},{flushing},{writer.Length}"));''')
    path.write_text(source)
    path = root / "src/SlimFaas/SendClient.cs"
    source = path.read_text()
    anchor = 'global::SlimData.TailProbe.Mark("transport", elementId);'
    if source.count(anchor) != 1:
        raise ValueError("Missing or ambiguous transport anchor")
    path.write_text(source.replace(anchor,
        'global::SlimData.TailProbe.Mark("transport", QueueElementId(customRequest));'))


if __name__ == "__main__":
    install(Path(sys.argv[1]))
