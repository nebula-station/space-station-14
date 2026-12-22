from __future__ import annotations

import re
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OTHER_PLATFORM = re.compile(r"sys_platform == '(?:win32|emscripten)'")


def main() -> None:
    command = ["uv", "export", "--quiet", "--locked", "--no-dev", "--no-emit-project", "--no-annotate", "--no-header"]
    exported = subprocess.run(command, cwd=ROOT, check=True, capture_output=True, text=True).stdout
    blocks = re.split(r"\n(?=[A-Za-z])", exported.strip())
    kept = [re.sub(r" ; [^\\\n]*?(?= \\)", "", b) for b in blocks if not OTHER_PLATFORM.search(b.split("\n", 1)[0])]
    (ROOT / "requirements.txt").write_text("\n".join(kept) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
