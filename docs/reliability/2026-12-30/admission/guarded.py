"""Run the repository matrix with each original run_one in a monitored process."""
import hashlib
import json
from pathlib import Path
import runpy
import subprocess
import sys
from watch import watch

matrix = runpy.run_path(".bin/run-platform-matrix.py")
main = matrix["main"]


def role(config, suite, scenario, concurrency, variant, ordinal, output):
    phase = output.parent.name + "-" + output.name
    campaign = output.parents[1]
    env = config["environment"]
    name = config.get("prefix", "local") + "-" + phase
    base = Path("/var/home/core/slimfaas-pr506") / ("podman" if env == "podman" else "a30runs") / name
    volumes = []
    if env != "macos":
        subprocess.run(["podman", "machine", "ssh", "test", "!", "-e", str(base)], check=True)
        volumes = [str(base), str(base / "workload")]
        volumes.extend(str(base / ("workload/state" if env == "podman" else "state") / "data" / f"slimfaas-{i}")
                       for i in range(3))
    command = [sys.executable, "-B", __file__, "role", str(campaign / "config.json"), variant, str(ordinal), str(output)]
    stats = campaign / ("watch-" + phase)
    code = watch(stats, command, seconds=1500, reserve=4 if env == "macos" else 5, platform=env,
                 name=name, config=config.get("kubeconfig"), volumes=volumes)
    if code or (stats / "INCOMPLETE").exists():
        raise RuntimeError(f"Stopped {phase}. Preserve this incomplete attempt")
    if Path("artifacts/platform-measurement.json").exists():
        raise RuntimeError("Wait for writers")
    with (output / "verified-index.sha256").open("x") as stream:
        for path in sorted(output.rglob("*")):
            if path.name != "verified-index.sha256" and path.is_file() and not path.is_symlink():
                with path.open("rb") as source:
                    print(hashlib.file_digest(source, "sha256").hexdigest(), " ./" + str(path.relative_to(output)), file=stream)
    if env == "macos" and "2097152" in config.get("workload_args", []):
        subprocess.run([sys.executable, "-B", Path(__file__).with_name("archive.py"), output], check=True)
    if env != "macos":
        if "2097152" in config.get("workload_args", []) and (output / "workload/results.json").is_file():
            if env == "kubernetes" and not json.loads((output / "controller/shutdown.json").read_text())["passed"]:
                raise RuntimeError("No shutdown proof")
            with Path(__file__).with_name("vault.py").open("rb") as source:
                subprocess.run(["podman", "machine", "ssh", "sudo", "python3", "-", str(base)],
                               stdin=source, check=True)
        subprocess.run(["podman", "machine", "ssh", "sudo fstrim -v /"], check=True)
    return Path(json.loads((output / "execution.json").read_text())["raw"])


if __name__ == "__main__":
    if sys.argv[1] == "role":
        path, variant, ordinal, output = sys.argv[2:]
        # The dedicated kind mount has a different VM root. Inside pods the
        # campaign controller still owns /evidence/runs/<unique namespace>.
        export = matrix["export_vm"]
        matrix["main"].__globals__["export_vm"] = lambda rel, dest: export(
            "a30" + rel if rel.startswith("runs/") else rel, dest)
        matrix["run_one"](json.loads(Path(path).read_text()), "http", "slimdata-set", None, variant, int(ordinal),
                          Path(output))
    else:
        if "--blocks" not in sys.argv or sys.argv[sys.argv.index("--blocks") + 1] != "http":
            raise ValueError("This wrapper supports --blocks http only")
        main.__globals__["run_one"] = role
        sys.exit(main())
