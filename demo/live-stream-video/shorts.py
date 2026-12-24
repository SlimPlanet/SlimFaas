"""Cut three captioned, 45-second portrait stories from the SlimFaas film masters."""
import argparse
import math
from pathlib import Path
import subprocess
import tempfile
import textwrap

ROOT = Path(__file__).resolve().parents[2]
MASTER = "04440e17b051cd6a24db79331e2d691735c65638"
MEDIA = "docs/media/live-stream"
OUTPUT = ROOT / "artifacts/live-stream-video/shorts"
FPS = 24
LENGTH = 45

# Each range starts and ends between spoken lines. The French take runs longer.
CUTS = {
    "scale-to-zero": [("house", 31.7, 77.5)],
    "scale-to-zero-fr": [("house-fr", 43.427, 91.10)],
    "queue": [("marketing", 0, 9.75), ("dashboard", 57.4, 88.15), ("marketing", 25.25, 30.75)],
    "agents": [("dashboard", 93.5, 109.35), ("dashboard", 110.5, 136.0), ("house", 71.9, 77.55)],
}

# Source time, crop (width:height:x:y), title, subtitle, takeaway.
# Show the last resolved dashboard state while the narrator finishes the line.
SCENES = {
    "queue": [
        (57.4, "840:390:840:348", "30 requests at once.", "HTTP 202 means the work is queued.", "30 accepted requests"),
        (66.4, "840:390:840:348", "Watch the queue.", "Queue depth drives the scaling rule.", "1 → 4 workers"),
        (79.5, "840:390:840:348", "Back to zero.", "Idle workers scale down after the burst.", "30 completed calculations"),
    ],
    "agents": [
        (93.5, "964:536:614:250", "Four local caches.", "Each pod keeps its own tool catalog.", "2 evaluators  +  2 audit pods"),
        (101.8, "964:536:614:250", "One broadcast.", "Every ready replica gets the update.", "4 cache invalidations"),
        (110.5, "864:676:1006:215", "One agent result.", "Each subscription tracks its own progress.", "2 independent subscriptions"),
        (115.92, "1000:696:594:192", "Two subscribers.", "One replica per function handles this attempt.", "1 evaluator  +  1 audit pod"),
        (130.8, "424:240:74:642", "Both acknowledged.", "A retry can deliver the same message again.", "0 lag on both subscriptions"),
    ],
}


def source(directory, name):
    """Use immutable media already in #553. Never substitute the other marketing cut on main."""
    target = directory / name
    if not target.exists():
        with target.open("wb") as file:
            subprocess.run(["git", "show", f"{MASTER}:{MEDIA}/{name}"], cwd=ROOT, stdout=file, check=True)
    return target


def clock(value):
    hour, minute, second = value.split(":")
    return int(hour) * 3600 + int(minute) * 60 + float(second)


def timestamp(seconds):
    ms = round(1000 * seconds)
    return f"00:00:{ms // 1000:02}.{ms % 1000:03}"


def captions(path, start, end):
    for block in path.read_text(encoding="utf-8").strip().split("\n\n"):
        if " --> " not in block:
            continue
        times, *lines = block.splitlines()
        a, b = map(clock, times.split(" --> "))
        if a >= start and b <= end:
            yield a, b, " ".join(lines)


def label(text, size, y, color="122137", bold=True):
    font = "Inter Bold" if bold else "Inter"
    return f"drawtext=font='{font}':text='{text}':x=64:y={y}:fontsize={size}:fontcolor=0x{color}"


def caption_filters(cues, at, stop):
    """Keep caption times relative to the shot, including cues that span a cut."""
    for a, b, words in cues:
        if a >= stop or b <= at:
            continue
        lines = textwrap.wrap(words, 40, break_on_hyphens=False)
        if len(lines) > 3:
            raise ValueError(f"Caption too long: {words}")
        for n, line in enumerate(lines):
            line = line.replace("'", "’").replace(":", r"\:")
            yield label(line, 40, 1180 + 51*n) + f":enable='gte(t,{a-at})*lt(t,{b-at})'"


def dashboard(graph, index, edition, start, end, cues):
    """Reframe the real dashboard, keeping the house film's 4:5 layout and masthead."""
    shots = [row for row in SCENES[edition] if start <= row[0] < end]
    graph.append(f"[{index}:v]split={len(shots)}" + "".join(f"[s{index}_{j}]" for j in range(len(shots))))
    pieces = []
    for j, (at, crop, title, detail, metric) in enumerate(shots):
        stop = shots[j + 1][0] if j + 1 < len(shots) else end
        # Skip the navigation and loading screen before showing the two lag counters.
        begin, finish = (133.1, 135.65) if math.isclose(at, 130.8) else (at, stop)
        filters = [
            f"trim=start={begin-start}:end={finish-start}", "setpts=PTS-STARTPTS",
            f"crop={crop}", "scale=952:636:force_original_aspect_ratio=decrease:force_divisible_by=2",
            "setsar=1", "pad=952:636:(ow-iw)/2:(oh-ih)/2:color=0xf6f9fc",
            "pad=1080:1350:64:390:color=white", "fps=24",
            f"tpad=stop_mode=clone:stop_duration={stop-at}", f"trim=duration={stop-at}",
            label(title, 77, 171), label(detail, 36, 282, "455973", False),
            label("KUBERNETES RECORDING", 23, 354, "0000ff"), label(metric, 43, 1055, "0000ff"),
            "drawbox=x=64:y=1145:w=952:h=2:color=0xcdd5df:t=fill",
        ]
        filters.extend(caption_filters(cues, at, stop))
        graph.append(f"[s{index}_{j}]" + ",".join(filters) + f"[p{index}_{j}]")
        pieces.append(f"[p{index}_{j}]")
    graph.append("".join(pieces) + f"concat=n={len(shots)}:v=1:a=0[board{index}]")
    graph.append(f"[board{index}][bar{index}]overlay=0:0:eof_action=repeat[v{index}]")


def render(edition, directory, output):
    shots = CUTS[edition]
    speed = sum(b-a for _, a, b in shots) / LENGTH
    args, graph, streams = [], [], []
    offset = 0
    vtt = ["WEBVTT", ""]
    for i, (name, start, end) in enumerate(shots):
        path = source(directory, name + ".mp4")
        args += ["-ss", str(start), "-t", str(end-start), "-i", str(path)]
        cues = list(captions(source(directory, ("captions" if name == "dashboard" else name) + ".vtt"), start, end))
        if not cues:
            raise ValueError(f"No captions for {name} at {start}")
        for a, b, words in cues:
            vtt += [f"{timestamp((offset+a-start)/speed)} --> {timestamp((offset+b-start)/speed)}", words, ""]
        if name == "dashboard":
            dashboard(graph, i, edition, start, end, cues)
        else:
            graph.append(f"[{i}:v]setpts=PTS-STARTPTS,setsar=1,fps={FPS}[v{i}]")
        graph.append(f"[{i}:a]asetpts=PTS-STARTPTS,afade=in:d=0.01,afade=out:st={end-start-.02}:d=0.02[a{i}]")
        streams.append(f"[v{i}][a{i}]")
        offset += end-start
    bars = [f"[bar{i}]" for i, (name, _, _) in enumerate(shots) if name == "dashboard"]
    if bars:
        args += ["-t", "0.1", "-i", str(source(directory, "marketing.mp4"))]
        graph.insert(0, f"[{len(shots)}:v]crop=1080:116:0:0,split={len(bars)}" + "".join(bars))
    graph.append("".join(streams) + f"concat=n={len(shots)}:v=1:a=1[film][voice]")
    graph.append(f"[film]setpts=PTS/{speed},fps={FPS},tpad=stop_mode=clone:stop_duration=0.5,"
                 f"trim=end_frame={FPS*LENGTH},format=yuv420p[out]")
    graph.append(f"[voice]atempo={speed},apad,atrim=duration={LENGTH}[audio]")
    target = output / f"SlimFaas-{edition}.mp4"
    subprocess.run(["ffmpeg", "-nostdin", "-y", "-v", "error", "-filter_complex_threads", "2",
                    *args, "-filter_complex", ";".join(graph), "-map", "[out]", "-map", "[audio]",
                    "-map_chapters", "-1", "-map_metadata", "-1",
                    "-c:v", "libx264", "-threads", "4", "-preset", "veryfast", "-crf", "18",
                    "-c:a", "aac", "-b:a", "112k", "-movflags", "+faststart",
                    "-metadata:s:a:0", "language=" + ("fra" if edition.endswith("-fr") else "eng"), target], check=True)
    target.with_suffix(".vtt").write_text("\n".join(vtt), encoding="utf-8")
    print(target, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--edition", choices=CUTS)
    parser.add_argument("--output", type=Path, default=OUTPUT)
    options = parser.parse_args()
    options.output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as work:
        for name in ([options.edition] if options.edition else CUTS):
            render(name, Path(work), options.output)
