"""Disable the two optimizations in private source archives for the allocation study."""

import sys
from pathlib import Path

path = Path(sys.argv[1]) / "src/SlimData/IndexedQueue.cs"
stage = sys.argv[2]
source = path.read_text()
if stage == "direct":
    begin = source.index("        if (pushes.Length == 1)")
    end = source.index("    internal IndexedQueue Set(", begin)
    source = (
        source[:begin]
        + """        var queue = this;
        foreach (var push in pushes)
            if (queue.Find(push.ElementId) is null)
                queue = queue.Set(NewMessage(push));
        return queue;
    }

"""
        + source[end:]
    )
elif stage == "builder":
    begin = source.index("        SlimDataBatchOperation? previous = null;")
    end = source.index("        foreach (var push in pushes)", begin)
    source = source[:begin] + source[end:]
    begin = source.index("            // Reuse only immutable metadata")
    end = source.index("            long ordinal = copy._next++;", begin)
    source = source[:begin] + "            var element = NewMessage(push);\n" + source[end:]
else:
    assert stage == "share"
path.write_text(source)
