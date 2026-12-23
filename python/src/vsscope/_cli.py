"""Command-line entry point for the pip-installed VSScope package."""

from __future__ import annotations

import os
import site
import subprocess
import sys
from pathlib import Path

from . import __version__

_HELP_TEXT = f"""VSScope {__version__} — VapourSynth Editor, Strict WYSIWYG Previewer & A/B Comparator

Usage:
  vsscope                                        Launch VSScope
  vsscope <script.vpy | video | image>           Open and preview file
  vsscope preview <file> [--frame N]             Open and seek to frame N
  vsscope compare <fileA> <fileB> [--frame N]    Compare two videos or images (Wipe)
  vsscope ctl goto <N>                           Seek running preview window to frame N
  vsscope ctl focus                              Bring running VSScope window to front

Options:
  --frame <N>                    Seek to frame N after opening
  --theme <dark|light|system>    Override UI theme for this session
  --fe-pipe <name>               Attach FlowEncode named pipe bridge (F9)
  -h, --help                     Show this help message and exit
  -V, --version                  Show version and exit
"""


def _find_binary() -> Path:
    exe_name = "VSScope.exe" if os.name == "nt" else "VSScope"
    bundled = Path(__file__).resolve().parent / "bin" / exe_name
    if bundled.is_file():
        return bundled
    raise FileNotFoundError(
        f"Bundled VSScope binary not found at {bundled}. "
        "Please reinstall vsscope from a platform wheel."
    )


def _build_env() -> dict[str, str]:
    env = os.environ.copy()
    env.setdefault("VSSCOPE_PYTHON", sys.executable)

    # Propagate active virtualenv / site-packages so embedded VapourSynth sees installed packages.
    extra_paths: list[str] = []
    if hasattr(site, "getsitepackages"):
        try:
            extra_paths.extend(p for p in site.getsitepackages() if os.path.isdir(p))
        except Exception:
            pass
    user_site = site.getusersitepackages()
    if isinstance(user_site, str) and os.path.isdir(user_site):
        extra_paths.append(user_site)

    if extra_paths:
        existing = env.get("PYTHONPATH", "")
        parts = [p for p in extra_paths if p not in existing.split(os.pathsep)]
        if parts:
            env["PYTHONPATH"] = os.pathsep.join(parts + ([existing] if existing else []))
    return env


def main(argv: list[str] | None = None) -> int:
    args = list(sys.argv[1:] if argv is None else argv)

    if any(a in ("-h", "--help") for a in args):
        print(_HELP_TEXT, end="")
        return 0
    if any(a in ("-V", "--version") for a in args):
        print(f"vsscope {__version__}")
        return 0

    try:
        binary = _find_binary()
    except FileNotFoundError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    env = _build_env()
    cmd = [str(binary), *args]
    is_ctl = len(args) > 0 and args[0].lower() == "ctl"

    if is_ctl:
        return subprocess.run(cmd, env=env, check=False).returncode

    if os.name == "nt":
        creationflags = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        subprocess.Popen(cmd, env=env, creationflags=creationflags)
    else:
        subprocess.Popen(cmd, env=env, start_new_session=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
