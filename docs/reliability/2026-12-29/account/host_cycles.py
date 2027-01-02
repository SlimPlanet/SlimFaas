"""Sample macOS rusage_info_v4 during the separate hardware control."""
import ctypes as c
from pathlib import Path
import sys
import host_usage


def usage(pid):
    # The v4 layout extends v2. See sys/resource.h, including the 16-byte UUID.
    data = (c.c_uint64 * 37)()
    if host_usage.lib.proc_pid_rusage(int(pid), 4, c.byref(data)):
        return None
    scale = host_usage.ratio[0] / host_usage.ratio[1] / 1e9
    return dict(start=data[10], user_s=data[2] * scale, kernel_s=data[3] * scale,
                wakeups=data[5], pageins=data[6], read=data[18], written=data[19],
                logical_write=data[29], instructions=data[31], cycles=data[32])


if __name__ == "__main__":
    host_usage.usage = usage
    host_usage.watch(Path(sys.argv[1]).resolve())
