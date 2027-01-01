"""Orchestrate the depth profile of run-admission-backlog.py. Never resume a partial run."""
import csv
import ctypes
import json
import os
import re
from pathlib import Path
import runpy
import signal
import sqlite3
import subprocess
import sys
import tempfile
import time
import uuid

GUARD = Path(__file__).with_name("queue_depth_guard.py")
budget = runpy.run_path(str(GUARD))["budget"]


def accepted(db, path, count, size, mixed):
    db.execute("PRAGMA cache_size=-8192")
    db.execute("PRAGMA temp_store=FILE")
    db.execute("CREATE TABLE expected(id INTEGER PRIMARY KEY, element TEXT UNIQUE, bytes INTEGER, "
               "digest TEXT, ticks INTEGER, seen INTEGER DEFAULT 0)")
    with path.open() as stream:
        for index, gateway, status, element, length, digest, ticks, *stamp in csv.reader(stream):
            if stamp and (len(stamp) != 1 or int(stamp[0]) <= 0):
                raise ValueError("Invalid completion time")
            key = int(index)
            expected = 2097152 if mixed and key % 20 == 19 else size
            if (not 0 <= key < count or int(gateway) != key % 3 or status != "202" or
                    int(length) != expected or str(uuid.UUID(element)) != element or
                    len(bytes.fromhex(digest)) != 32 or int(ticks) <= 0):
                raise ValueError(f"Bad acceptance for request {index}")
            db.execute("INSERT INTO expected VALUES (?,?,?,?,?,0)", (key, element, expected, digest, int(ticks)))
    if db.execute("SELECT COUNT(*) FROM expected").fetchone()[0] != count:
        raise ValueError("Incomplete acceptance journal")
    db.commit()


def reconcile(db, directory):
    totals = dict(received=0, duplicate=0, invalid=0)
    for journal in directory.glob("receipts-*.jsonl"):
        with journal.open() as stream:
            for line in stream:
                item = json.loads(line)
                row = db.execute("SELECT element, bytes, digest, seen FROM expected WHERE id=?", (item["id"],)).fetchone()
                if (not row or item["function"] != "chaos" or item["status"] != 200 or
                        row[:3] != (item["element_id"], item["bytes"], item["sha256"])):
                    totals["invalid"] += 1
                elif row[3]:
                    totals["duplicate"] += 1
                else:
                    db.execute("UPDATE expected SET seen=1 WHERE id=?", (item["id"],))
                    totals["received"] += 1
    totals["missing"] = db.execute("SELECT COUNT(*) FROM expected WHERE seen=0").fetchone()[0]
    return totals


def read_metrics(raw):
    values = {}
    for line in raw.decode().splitlines():
        if line.startswith("#") or not line:
            continue
        key, _, value = line.partition(" ")
        if key.endswith('{function="chaos"}'):
            key = key.split("{")[0]
        if "{" not in key and key.startswith(("slimdata_state_", "slimdata_snapshot_", "slimdata_process_",
                "slimdata_wal_", "slimdata_command_batch_last_", "slimfaas_function_queue_", "process_", "dotnet_totalmemory",
                "dotnet_gc_allocated", "slimdata_raft_applied", "slimdata_raft_has_leader")):
            values[key] = float(value)
    return values


def at_depth(nodes, expected):
    return len(nodes) == 3 and all(
        n.get("slimdata_state_queue_items") == n.get("slimfaas_function_queue_ready_items") == expected and
        n.get("slimfaas_function_queue_in_flight_items") == n.get("slimfaas_function_queue_retry_pending_items") == 0
        for n in nodes)


def io_bytes(pid):
    """Kernel accounting for the process. This excludes writes by other processes."""
    if sys.platform == "darwin":
        # Darwin rusage_info_v2 ends with two 64-bit counters after UUID and 16 fields.
        info = (ctypes.c_uint64 * 20)()
        if ctypes.CDLL(None).proc_pid_rusage(pid, 2, ctypes.byref(info)) == 0:
            return info[19]
    elif sys.platform == "linux":
        path = Path("/proc") / str(pid) / "io"
        data = dict(line.split(": ") for line in path.read_text().splitlines())
        return int(data["write_bytes"])
    return None


def node_pids(records, platform):
    pids = {}
    for line in records:
        match = re.match(r"\[node/slimfaas-(\d+)\] (runtime|started) pid=(\d+)", line)
        if match and (match[2] == "runtime" or platform == "linux"):
            # macOS launches a wrapper. Linux starts the runtime directly.
            pids[int(match[1])] = int(match[3])
    return pids


def verify_node(node, mode, pid):
    if node.get("slimdata_process_id") != pid or node.get("slimdata_snapshot_mode") != "ABCDE".index(mode):
        raise ValueError(f"Unexpected runtime or snapshot mode for pid {pid}, expected {mode}")
    counters = ["clone_attempts", "clones", "compared_bytes", "reused_bytes"]
    if mode in ("A", "B"):
        counters.extend(["block_writers", "written_blocks"])
    if mode == "A":
        counters.append("overlap_entries")
    if mode not in ("C", "E") and any(node.get(f"slimdata_snapshot_{key}_total") != 0 for key in counters):
        raise ValueError(f"Unexpected snapshot path for {mode}")


def publications(records, result):
    """Match published writers to runtime nodes, including the second generation."""
    modes = "ABCDE"
    allowed = {"A": "A", "B": "B", "C": "CD", "D": "D", "E": "BC"}
    nodes = {int(node["pid"]): (i, phase, int(node["slimdata_snapshot_published_total"]))
             for phase in ("checkpoint" if "checkpoint" in result else "full", "drained")
             for i, node in enumerate(result[phase]["nodes"])}
    seen = {pid: 0 for pid in nodes}
    latest = {}
    for line in records:
        if "SnapshotPathV1 " not in line:
            continue
        prefix, fields = line.split("SnapshotPathV1 ", 1)
        epoch, pid, index, term, requested, actual, choice, outcome, attempt, clone, *counts = fields.split()
        pid, index = int(pid), int(index)
        node, phase, _ = nodes[pid]
        mode, path = modes[int(requested)], modes[int(actual)]
        compared, reused, checks, matches, writes = map(int, counts)
        if (not prefix.startswith(f"[node/slimfaas-{node}]") or mode != result["mode"]
                or path not in allowed[mode] or index <= latest.get(pid, -1)
                or attempt not in ("True", "False") or clone not in ("True", "False")
                or (clone == "True") != (path == "C") or (path == "C" and attempt != "True")
                or (mode in "ABD" and attempt != "False")
                or (path != "C" and any((compared, reused, checks, matches)))
                or (path in "AB" and writes) or not 0 <= reused <= compared or not 0 <= matches <= checks):
            raise ValueError(f"Invalid snapshot trace for {pid} at {index}")
        latest[pid] = index
        seen[pid] += 1
        yield dict(node=node, pid=pid, generation=phase, epoch_ms=int(epoch), index=index, term=int(term),
                   mode=mode, path=path, choice=choice, outcome=outcome, attempted=int(attempt == "True"),
                   cloned=int(clone == "True"), compared_B=compared, reused_B=reused,
                   comparisons=checks, matches=matches, writes=writes)
    # A sampled counter can lag behind the last local publication at shutdown.
    if any(seen[pid] < boundary for pid, (_, _, boundary) in nodes.items()):
        raise ValueError("Incomplete publication trace")


def storage(root):
    result = []
    for i in range(3):
        data = root / "state/data" / f"slimfaas-{i}"
        if (root / "nodes-0").exists():
            data = data.parent / f"volume-{i}" / data.name
        if not data.is_dir():
            raise ValueError(f"Missing node {i}")
        total = allocated = files = snapshots = 0
        for path in data.rglob("*"):
            try:
                info = path.stat()
            except FileNotFoundError:
                continue
            total += info.st_size
            allocated += info.st_blocks * 512
            if path.parent.name == "files" and path.suffix == ".bin":
                files += 1
            if path.name.replace("-", "").isdigit() and "-" in path.name:
                snapshots += info.st_size
        marker = data / "wal/slimdata-chunk-size"
        chunk = int(marker.read_text()) if marker.exists() else os.sysconf("SC_PAGE_SIZE")
        result.append(dict(bytes=total, allocated=allocated, files=files, snapshots=snapshots, chunk=chunk))
    return result


def campaign(args, output, ports, chaos, command, load, env, count, timeout):
    size = args.payload_bytes
    estimate = budget(count, size, args.mixed)
    if args.traffic_worker:
        estimate += 350_000_000
    files = 3 * count if size > 1048576 else 3 * (count // 20 if args.mixed else 0)
    groups = []
    guard = subprocess.Popen([sys.executable, "-B", str(GUARD), str(output), str(os.getpid()), str(estimate),
                              str(files), str(int(time.time()) + 3 * timeout + 180)], start_new_session=True)
    try:
        for _ in range(150):
            if guard.poll() is not None:
                detail = output / "INCOMPLETE"
                raise RuntimeError("Preflight failed: " + (detail.read_text() if detail.exists() else "guard lost"))
            if (output / "guard.ready").exists():
                break
            time.sleep(.1)
        else:
            raise TimeoutError("Guard startup timed out")
        if args.wal_chunk_bytes:
            runpy.run_path(str(Path(__file__).with_name("run-platform-workload.py")))["prepare_fresh_wal"](
                output / "state", args.wal_chunk_bytes)
            if args.durable_files:
                for i in range(3):
                    source = output / "state/data" / f"slimfaas-{i}"
                    volume = source.parent / f"volume-{i}"
                    volume.mkdir()
                    source.rename(volume / source.name)
        with tempfile.TemporaryDirectory(dir=output) as temp:
            db = sqlite3.connect(Path(temp) / "index")
            try:
                result = run(args, output, ports, chaos, command, load, env, count, timeout, guard, db, groups)
            finally:
                db.close()
        if guard.poll() is not None:
            raise RuntimeError("Guard exited early")
        (output / "feature-results.json").write_text(json.dumps(result, indent=2))
    finally:
        (output / "guard.done").touch()
        guard.wait(timeout=12)
        if os.environ.get("QUEUE_DEPTH_ARCHIVE") == "1":
            storage_tools = runpy.run_path(str(GUARD.with_name("queue_depth_storage.py")))
            (output / "groups.json").write_text(json.dumps(groups))
            if storage_tools["clean"](output, groups):
                (output / "sealed").touch()
            else:
                print("Incomplete journal cleanup, retain original evidence", file=sys.stderr)
    if guard.returncode or (output / "INCOMPLETE").exists():
        raise RuntimeError("Resource guard interrupted campaign")
    return result["Integrity"]


def run(args, output, ports, chaos, command, load, env, count, timeout, guard, db, groups):
    request = chaos["request"]
    traffic = None
    if args.traffic_worker:
        traffic = runpy.run_path(str(GUARD.with_name("queue_depth_traffic.py")))["Traffic"](args, output, ports, chaos)
    receipts = output / "receipts"
    result = {"mode": args.snapshot_mode, "messages": count, "size": args.payload_bytes, "mixed": args.mixed, "Integrity": False}
    deadline = time.time() + 3 * timeout + 180
    with (output / "samples.jsonl").open("x") as samples, (output / "cluster.log").open("x") as log:
        def monitor(phase):
            if guard.poll() is not None or cluster.poll() is not None or time.time() > deadline:
                raise RuntimeError("Cluster or resource guard lost")
            nodes = []
            for i, port in enumerate(ports):
                status, _, raw = request(port, "/metrics", timeout=5)
                if status != 200:
                    raise RuntimeError("Missing node metrics")
                node = read_metrics(raw)
                if i in pids:
                    if args.legacy_control and "slimdata_snapshot_mode" in node:
                        raise ValueError("Unexpected legacy binary")
                    if "slimdata_snapshot_mode" in node:
                        verify_node(node, args.snapshot_mode, pids[i])
                    node["pid"] = pids[i]
                    node["gateway"] = port
                    node["kernel_write_bytes"] = io_bytes(pids[i])
                nodes.append(node)
            record = dict(time=time.time(), phase=phase, pid=os.getpid(), deadline=deadline, nodes=nodes)
            print(json.dumps(record), file=samples, flush=True)
            (output / "heartbeat.json").write_text(json.dumps(record))
            return nodes

        def barrier(phase, expected):
            until = time.monotonic() + timeout
            while time.monotonic() < until:
                nodes = monitor(phase)
                if traffic and phase == "drained":
                    traffic.progress()
                if at_depth(nodes, expected) and all("slimdata_snapshot_mode" in n for n in nodes):
                    for i, node in enumerate(nodes):
                        verify_node(node, args.snapshot_mode, pids[i])
                    disk = storage(output)
                    if any(d["chunk"] != (args.wal_chunk_bytes or os.sysconf("SC_PAGE_SIZE")) for d in disk):
                        raise ValueError("Unexpected WAL geometry")
                    if expected and any(receipts.glob("receipts-*.jsonl")):
                        raise ValueError("Early delivery")
                    if expected:
                        large = count // 20 if args.mixed else count if args.payload_bytes > 1048576 else 0
                        copies = sum(d["files"] for d in disk)
                        if (not large and copies) or copies < large * (2 if args.durable_files else 1):
                            raise ValueError(f"Unexpected Files path at {phase}: {copies} copies for {large} bodies")
                    if expected or not any(d["files"] for d in disk):
                        result[phase] = dict(nodes=nodes, disk=disk, time=time.time())
                        (output / (phase + ".json")).write_text(json.dumps(result[phase]))
                        return
                time.sleep(.75)
            raise TimeoutError(phase)

        for generation in range(2):
            start = time.monotonic()
            cmd = command + [str(generation)] if args.durable_files else command
            cluster = subprocess.Popen(cmd, stdout=log, stderr=subprocess.STDOUT, start_new_session=True, env=env)
            groups.append(cluster.pid)
            try:
                def ready():
                    if cluster.poll() is not None or guard.poll() is not None:
                        raise RuntimeError("Startup failed")
                    return all(request(port, "/ready", timeout=2)[0] == 200 for port in ports)
                chaos["wait_until"]("three nodes", ready, timeout)
                result["restart_s" if generation else "start_s"] = time.monotonic() - start
                with (output / "cluster.log").open(errors="replace") as records:
                    pids = node_pids(records, sys.platform)
                if len(set(pids.values())) != 3:
                    raise RuntimeError("Missing or repeated node PID")
                if traffic:
                    traffic.ready()
                    if args.metrics_control:
                        if any(os.getpgid(pid) != cluster.pid for pid in pids.values()):
                            raise ValueError("Unrelated metrics control PID")
                        def valid_control():
                            nodes = monitor("control")
                            return all(n.get("slimdata_process_id") == n["pid"] or args.legacy_control for n in nodes)
                        chaos["wait_until"]("control counters", valid_control, 30)
                        traffic.load("control", 12000)
                        if not valid_control():
                            raise ValueError("Lost control PID")
                        return result | {"Integrity": True}
                for port in ports:
                    if request(port, "/function/chaos/health", timeout=35)[0] != 200:
                        raise RuntimeError("Worker is not ready")
                if not generation:
                    if traffic:
                        traffic.phase("idle")
                    barrier("empty", 0)
                    client = subprocess.Popen(load, start_new_session=True)
                    groups.append(client.pid)
                    if traffic:
                        traffic.begin("fill")
                    try:
                        end = time.monotonic() + timeout
                        while client.poll() is None:
                            monitor("fill")
                            if traffic:
                                traffic.progress()
                            if time.monotonic() > end:
                                raise TimeoutError("fill")
                            time.sleep(.75)
                    finally:
                        if client.poll() is None:
                            client.terminate()
                            try:
                                client.wait(timeout=8)
                            except subprocess.TimeoutExpired:
                                client.kill()
                                client.wait()
                    if traffic:
                        traffic.finish()
                    if client.returncode:
                        raise RuntimeError("Fill failed, retain journal")
                    result["fill_s"] = float((output / "fill-seconds").read_text())
                    accepted(db, output / "accepted.csv", count, args.payload_bytes, args.mixed)
                    barrier("full", count)
                    if traffic:
                        traffic.snapshot()
                        barrier("checkpoint", count)
                        traffic.begin_restart()
                else:
                    barrier("restored", count)
                    if traffic:
                        traffic.restore()
                        barrier("release-ready", count)
                        traffic.begin("drain")
                    start = time.monotonic()
                    (output / "release").touch(exist_ok=False)
                    barrier("drained", 0)
                    result["drain_s"] = time.monotonic() - start
                    if traffic:
                        traffic.finish()
                        traffic.retention()
            finally:
                if cluster.poll() is None:
                    cluster.send_signal(signal.SIGINT)
                    try:
                        cluster.wait(timeout=60)
                    except subprocess.TimeoutExpired:
                        os.killpg(cluster.pid, signal.SIGTERM)
                        cluster.wait(timeout=10)
                        raise
                if traffic:
                    traffic.close()
    if (args.snapshot_mode == "D" and args.payload_bytes == 128 and count >= 10000 and
            any(not node.get("slimdata_snapshot_written_blocks_total") for node in result["drained"]["nodes"])):
        raise ValueError("D needs positive block writes on every member during drain")
    if not args.durable_files and args.payload_bytes == 128 and count >= 10000:
        with (output / "cluster.log").open(errors="replace") as records:
            result["traced_publications"] = sum(1 for _ in publications(records, result))
    result.update(reconcile(db, receipts))
    result["Integrity"] = result["received"] == count and not any(
        result[k] for k in ("invalid", "missing", "duplicate"))
    result["http_ms"] = [db.execute("SELECT ticks FROM expected ORDER BY ticks LIMIT 1 OFFSET ?",
                        ((count * p - 1) // 100,)).fetchone()[0] / 10000 for p in (50, 95, 99)]
    return result
