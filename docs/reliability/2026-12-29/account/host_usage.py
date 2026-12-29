"""Attach macOS rusage_info_v2 to the repository's existing host sampler."""
import ctypes as c
import json
from pathlib import Path
import runpy
import sys
import time

base = runpy.run_path(str(Path(__file__).resolve().parents[2] / "2026-12-28/final/replay/host.py"))
lib = base["lib"]
ratio = (c.c_uint * 2)()
if lib.mach_timebase_info(ratio) or not ratio[1]:
    raise RuntimeError("Missing mach timebase")


def usage(pid):
    # sys/resource.h, rusage_info_v2 begins with a 16-byte UUID.
    data = (c.c_uint64 * 20)()
    if lib.proc_pid_rusage(int(pid), 2, c.byref(data)):
        return None
    scale = ratio[0] / ratio[1] / 1e9
    return dict(start=data[10], user_s=data[2] * scale, kernel_s=data[3] * scale,
                wakeups=data[5], pageins=data[6], read=data[18], written=data[19])


def watch(folder):
    while True:
        t = time.monotonic()
        try:
            row = base["sample"](folder)
            row["rusage"] = {pid: usage(pid) for pid in row["procs"]}
            row["observed"] = time.time()
            print(json.dumps(row), flush=True)
        except (OSError, RuntimeError, ValueError) as error:
            print(json.dumps(dict(utc=time.time(), error=str(error))), flush=True)
        time.sleep(max(.1, 1 - (time.monotonic() - t)))


if __name__ == "__main__":
    watch(Path(sys.argv[1]).resolve())
