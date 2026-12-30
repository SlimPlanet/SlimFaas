"""Prepare one official comparison using a single runtime on fresh volumes."""
import argparse
import json
from pathlib import Path


def config(root, name, platform, left, right, duration, clients, sizes, paced, journal=True):
    runtime = str(root / "guard/SlimFaas")
    driver = str(root / "official/SlimFaas.Benchmarks.dll")
    source = (root / "guard.commit").read_text().strip()
    options = dict(environment=platform, benchmark=driver, compare_command=["dotnet", driver],
                   memorylab=str(root / "memory/SlimFaas.MemoryLab.dll"),
                   before_commit=source, after_commit=source,
                   workload_args=["--duration", str(duration), "--warmup", "5" if duration >= 60 else "3",
                                  "--repetitions", "1", "--payload-bytes", sizes, "--concurrency", clients,
                                  "--async-paced-messages", str(paced)])
    if not journal:
        options["workload_args"].append("--no-http-journal")
    native = 16 if platform == "macos" else 4
    if platform != "macos":
        options["prefix"] = "slimfaas-pr506-p30" + name
        tools, app = [line.split()[0] for line in (root / "image-id").read_text().splitlines()]
        runtime = "sha256:" + tools
        if platform == "kubernetes":
            options["controller_image"] = (root / "controller.digest").read_text().strip()
            options["kubeconfig"] = str(root / "kubeconfig")
            runtime = (root / "runtime.digest").read_text().strip()
            options["phase_timeout_seconds"] = 900
    for side, size in (("before", left), ("after", right)):
        options[side] = runtime
        if size != native:
            options[side + "_settings"] = {"wal-chunk-bytes": 1024 * size}
    return options


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("name")
    parser.add_argument("platform", choices=["macos", "podman", "kubernetes"])
    parser.add_argument("left", type=int, choices=[4, 16, 32, 64])
    parser.add_argument("right", type=int, choices=[4, 16, 32, 64])
    parser.add_argument("--duration", type=int, default=12)
    parser.add_argument("--clients", default="16")
    parser.add_argument("--sizes", default="4096")
    parser.add_argument("--paced", type=int, default=60)
    parser.add_argument("--journal", action=argparse.BooleanOptionalAction, default=True)
    args = parser.parse_args()
    args.root = args.root.resolve()
    with (args.root / (args.name + ".json")).open("x") as stream:
        json.dump(config(**vars(args)), stream, indent=2)
