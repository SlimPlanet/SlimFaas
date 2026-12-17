"""Build one edition of the Live Stream film using its bundled English voice."""
import argparse
from pathlib import Path
import subprocess
import sys

HERE = Path(__file__).resolve().parent


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("edition", choices=("educational", "marketing"))
    args = parser.parse_args()
    if args.edition == "marketing":
        editor = HERE / "marketing/render.py"
        mode = "marketing"
    else:
        editor = HERE / "render.py"
        mode = "educational"
    subprocess.run([sys.executable, HERE / "narrate.py", "--mode", mode], check=True)
    subprocess.run([sys.executable, editor], check=True)


if __name__ == "__main__":
    main()
