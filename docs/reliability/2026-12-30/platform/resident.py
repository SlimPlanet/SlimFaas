"""Sample only an isolated platform workload. Linux kB, Mac vmmap page counts."""
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time

MIB = 2 ** 20


def fields(path, whitelist, scale=1):
    result = {}
    for line in path.read_text().splitlines():
        key, value, *_ = line.split()
        if key.rstrip(":") in whitelist:
            result[key.rstrip(":")] = int(value) * scale
    return result


def mappings(lines):
    rss = anon = wal = wal_dirty = wal_anon = wal_files = largest = stacks = other = 0
    kind = None
    for line in lines:
        if line.startswith("Rss:"):
            value = int(line.split()[1])
            rss += value
            if kind == "wal":
                wal += value
                largest = max(largest, value)
            elif kind == "stack":
                stacks += value
            elif kind == "file":
                other += value
        elif line.startswith("Anonymous:"):
            anon += int(line.split()[1])
            if kind == "wal":
                wal_anon += int(line.split()[1])
        elif line.startswith(("Private_Dirty:", "Shared_Dirty:")) and kind == "wal":
            wal_dirty += int(line.split()[1])
        elif line[:1] in "0123456789abcdef" and "-" in line.split(" ", 1)[0]:
            kind = "wal" if "/wal/" in line else "stack" if "[stack" in line else "file" if "/" in line else None
            if kind == "wal":
                wal_files += 1
    return dict(map_rss=rss * 1024, map_anon=anon * 1024, map_wal=wal * 1024,
                wal_anon=wal_anon * 1024, wal_dirty=wal_dirty * 1024, wal_regions=wal_files,
                largest_wal=largest * 1024, stack=stacks * 1024, other_files=other * 1024)


def read_linux(nodes, full):
    results = {}
    sockets = {}
    if full:
        for name in ("tcp", "tcp6"):
            for row in (Path("/proc/net") / name).read_text().splitlines()[1:]:
                cols = row.split()
                ports = [int(col.split(":")[-1], 16) for col in cols[1:3]]
                if 3162 <= ports[1] <= 3164 or (ports[1] == 0 and 3162 <= ports[0] <= 3164):
                    sockets[cols[9]] = ports
    for pid in nodes:
        path = Path("/proc") / str(pid)
        result = fields(path / "status", {"VmRSS", "RssAnon", "RssFile", "RssShmem", "VmSwap"}, 1024)
        result["cpu_ticks"] = sum(map(int, (path / "stat").read_text().split()[13:15]))
        if full:
            result["ports"] = []
            for fd in (path / "fd").iterdir():
                try:
                    link = os.readlink(fd)
                except FileNotFoundError:
                    continue
                if link.startswith("socket:[") and (ports := sockets.get(link[8:-1])):
                    result["ports"].append(ports)
            with (path / "smaps").open() as stream:
                result.update(mappings(stream))
        results[pid] = result
    cg = Path("/sys/fs/cgroup")
    memory = fields(cg / "memory.stat", {"anon", "file", "file_mapped", "file_dirty", "kernel", "sock", "slab"})
    memory.update(fields(cg / "cpu.stat", {"nr_throttled", "throttled_usec", "usage_usec"}))
    memory["current"] = int((cg / "memory.current").read_text())
    memory["max"] = (cg / "memory.max").read_text().strip()
    memory["cpu_max"] = (cg / "cpu.max").read_text().strip()
    net = Path("/proc/net/snmp").read_text().splitlines()
    a, b = [line.split() for line in net if line.startswith("Tcp:")]
    memory["retrans"] = int(b[a.index("RetransSegs")])
    memory["cached_host"] = fields(Path("/proc/meminfo"), {"Cached"}, 1024)["Cached"]
    return dict(nodes=results, group=memory)


def nodes_linux():
    result = []
    for path in Path("/proc").glob("[0-9]*/cmdline"):
        try:
            cmd = path.read_bytes().strip(b"\0").split(b"\0")
        except (OSError, PermissionError):
            continue
        if cmd in ([b"/app/SlimFaas"], [b"/meter/SlimFaas"], [b"./SlimFaas"]):
            result.append(int(path.parent.name))
    return sorted(result)


def nodes_mac(executable):
    return [int(line.split()[0]) for line in subprocess.check_output(
        ["ps", "-axww", "-o", "pid=,command="], text=True).splitlines()
            if line.split(None, 1)[-1].strip() == executable]


def read_mac(nodes, full, directory):
    rss = subprocess.check_output(["ps", "-o", "pid=,rss=", "-p", ",".join(map(str, nodes))], text=True)
    values = {int(p): {"VmRSS": int(r) * 1024} for p, r in map(str.split, rss.splitlines())}
    if full:
        for pid in nodes:
            start = time.time()
            data = subprocess.run(["vmmap", "-wide", "-pages", str(pid)], text=True,
                                  stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=6)
            values[pid]["map_time"] = time.time() - start
            if data.returncode:
                raise RuntimeError(data.stderr[:250])
            # Only aggregate mapping metadata. Keep one example of a WAL row for format checks.
            pages = []
            for line in data.stdout.splitlines():
                if "/wal/" not in line:
                    continue
                match = re.search(r"\[\s*([0-9]+)\s+([0-9]+)\s+([0-9]+)", line)
                if not match:
                    raise ValueError("Unrecognized page counts " + line[:120])
                pages.append(int(match[2]))
                example = directory / "vmmap-example.txt"
                if not example.exists():
                    example.write_text(line.split("/wal/")[0].split("/Users/")[0] + " WAL\n")
            values[pid].update(wal_regions=len(pages), map_wal=sum(pages) * os.sysconf("SC_PAGE_SIZE"))
    return dict(nodes=values)


def mappings_mac(nodes, directory):
    start = time.time()
    data = read_mac(nodes, True, directory)
    return dict(start=start, end=time.time(), maps=data["nodes"])


def monitor(directory, process, runtime):
    linux = sys.platform.startswith("linux")
    nodes = []
    previous = 0
    disabled = False
    background = None
    pool = ThreadPoolExecutor(max_workers=1)
    with (directory / "resident.jsonl").open("x", buffering=1) as stream:
        while process.poll() is None:
            start = time.time()
            try:
                if len(nodes) != 3:
                    nodes = nodes_linux() if linux else nodes_mac(runtime)
                if len(nodes) == 3:
                    full = not disabled and start - previous > (0.45 if linux else 10.0)
                    if full:
                        previous = start
                    if not linux and background and background.done():
                        print(json.dumps(background.result()), file=stream)
                        background = None
                    if full and not linux and background is None:
                        background = pool.submit(mappings_mac, nodes, directory)
                    sample = read_linux(nodes, full) if linux else read_mac(nodes, False, directory)
                    print(json.dumps(dict(start=start, end=time.time(), **sample)), file=stream)
                else:
                    print(json.dumps(dict(start=start, found=nodes)), file=stream)
            except Exception as exc:
                print(json.dumps(dict(start=start, error=repr(exc))), file=stream)
                if not linux:
                    background = None
                    disabled = True
            time.sleep(max(.02, .125 - (time.time() - start)))
    pool.shutdown()


if __name__ == "__main__":
    directory = Path(sys.argv[1])
    runtime = sys.argv[2]
    with subprocess.Popen(sys.argv[3:]) as child:
        monitor(directory, child, runtime)
        sys.exit(child.wait())
