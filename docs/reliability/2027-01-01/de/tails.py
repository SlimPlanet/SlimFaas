"""Audit enqueue tails by completion order. These bins do not identify a causal snapshot."""
from contextlib import contextmanager
import csv
from pathlib import Path
import subprocess
import sys
import tarfile

root, out = map(Path, sys.argv[1:3])


@contextmanager
def accepted(run):
    if (run / "accepted.csv").is_file():
        with (run / "accepted.csv").open("rb") as stream:
            yield stream
    else:
        with subprocess.Popen(["zstd", "--long=29", "-dc", run / "journals.tar.zst"], stdout=subprocess.PIPE) as pipe:
            with tarfile.open(fileobj=pipe.stdout, mode="r|") as archive:
                first = archive.next()
                if not first.isfile() or first.name != "accepted.csv":
                    raise ValueError(run)
                yield archive.extractfile(first)
            while pipe.stdout.read(1024 * 1024):
                pass
            if pipe.wait():
                raise ValueError(run)


with (out / "tails.csv").open("w") as f:
    writer = csv.writer(f, lineterminator="\n")
    writer.writerow(["run", "fifth", "count", "p50_ms", "p95_ms", "p99_ms", "above_25_ms"])
    with (out / "capacity.csv").open() as source:
        for record in csv.DictReader(source):
            name = record["run"]
            with accepted(root / name) as lines:
                for i in range(1, 6):
                    values = sorted(int(next(lines).rsplit(b",", 1)[1]) for _ in range(200000))
                    writer.writerow([name, i, len(values), *(values[p*2000-1] / 10000 for p in (50, 95, 99)),
                                     sum(t > 250000 for t in values)])
                if lines.read(1):
                    raise ValueError(name)
