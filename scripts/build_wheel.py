#!/usr/bin/env python3
"""Build a self-contained PEP 427 platform wheel for VSScope."""

from __future__ import annotations

import argparse
import base64
import hashlib
import os
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PY_DIR = ROOT / "python"
PY_SRC = PY_DIR / "src" / "vsscope"
PYPROJECT = PY_DIR / "pyproject.toml"


def read_version() -> str:
    text = PYPROJECT.read_text(encoding="utf-8")
    m = re.search(r'^version\s*=\s*"([^"]+)"', text, re.MULTILINE)
    if not m:
        raise RuntimeError(f"Could not parse version from {PYPROJECT}")
    return m.group(1)


def default_platform_info() -> tuple[str, str]:
    sys_name = platform.system().lower()
    if sys_name == "windows":
        return "win-x64", "win_amd64"
    if sys_name == "linux":
        return "linux-x64", "manylinux_2_35_x86_64"
    raise RuntimeError(f"Unsupported build OS: {sys_name} (VSScope targets Windows x64 and Linux x64 only)")


def run(cmd: list[str], cwd: Path = ROOT) -> None:
    print("+", " ".join(cmd), flush=True)
    subprocess.run(cmd, cwd=str(cwd), check=True)


def to_pep440_version(raw: str) -> str:
    """Convert SemVer pre-release tags (e.g. 0.2.0-rc.1, 0.2.0-beta2) to PEP 440 (0.2.0rc1, 0.2.0b2)."""
    v = raw.strip().lstrip("v")
    m = re.fullmatch(r"(\d+\.\d+\.\d+)(?:[-.]?(alpha|a|beta|b|rc|pre|dev)[.-]?(\d*))?", v, re.IGNORECASE)
    if not m:
        return v
    base, pre, num = m.group(1), m.group(2), m.group(3)
    if not pre:
        return base
    pre_map = {"alpha": "a", "a": "a", "beta": "b", "b": "b", "rc": "rc", "pre": "rc", "dev": ".dev"}
    return f"{base}{pre_map[pre.lower()]}{num or '0'}"


def to_semver_version(raw: str) -> str:
    """Convert PEP 440 or SemVer version (e.g. 0.2.0rc1) to .NET SemVer (0.2.0-rc1)."""
    v = raw.strip().lstrip("v")
    m = re.fullmatch(r"(\d+\.\d+\.\d+)(?:[-.]?(alpha|a|beta|b|rc|pre|dev)[.-]?(\d*))?", v, re.IGNORECASE)
    if not m:
        return v
    base, pre, num = m.group(1), m.group(2), m.group(3)
    if not pre:
        return base
    return f"{base}-{pre.lower()}{num or '0'}"


def build_binaries(rid: str, stage_bin: Path, semver_version: str, self_contained: bool) -> None:
    run(["cargo", "build", "--release", "-p", "vsscope-worker"])
    worker_name = "vsscope-worker.exe" if rid.startswith("win-") else "vsscope-worker"
    worker_src = ROOT / "target" / "release" / worker_name
    if not worker_src.is_file():
        raise FileNotFoundError(f"Built worker binary missing: {worker_src}")

    sc_flag = "true" if self_contained else "false"
    publish_cmd = [
        "dotnet",
        "publish",
        str(ROOT / "src" / "VSScope.App" / "VSScope.App.csproj"),
        "-c",
        "Release",
        "-r",
        rid,
        "--self-contained",
        sc_flag,
        f"-p:Version={semver_version}",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        "-o",
        str(stage_bin),
    ]
    if self_contained:
        publish_cmd.extend([
            "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:EnableCompressionInSingleFile=true",
        ])
    run(publish_cmd)
    shutil.copy2(worker_src, stage_bin / worker_name)


def build_desktop_archive(version: str, rid: str, bin_dir: Path, archive_dir: Path) -> Path:
    archive_dir.mkdir(parents=True, exist_ok=True)
    root_folder = f"VSScope-{version}-{rid}"
    extra_files = [p for p in (ROOT / "LICENSE", ROOT / "README.md") if p.is_file()]

    if rid.startswith("win-"):
        out_path = archive_dir / f"{root_folder}.zip"
        with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
            for src in sorted(bin_dir.rglob("*")):
                if not src.is_file() or src.suffix.lower() in (".pdb", ".dbg"):
                    continue
                rel = src.relative_to(bin_dir).as_posix()
                write_zip_entry(zf, f"{root_folder}/{rel}", src.read_bytes(), executable=False)
            for doc in extra_files:
                write_zip_entry(zf, f"{root_folder}/{doc.name}", doc.read_bytes(), executable=False)
    else:
        out_path = archive_dir / f"{root_folder}.tar.gz"
        with tarfile.open(out_path, "w:gz", compresslevel=6) as tf:
            for src in sorted(bin_dir.rglob("*")):
                if not src.is_file() or src.suffix.lower() in (".pdb", ".dbg"):
                    continue
                rel = src.relative_to(bin_dir).as_posix()
                ti = tf.gettarinfo(str(src), arcname=f"{root_folder}/{rel}")
                ti.mode = 0o755 if is_unix_executable(rel) else 0o644
                with src.open("rb") as fh:
                    tf.addfile(ti, fh)
            for doc in extra_files:
                ti = tf.gettarinfo(str(doc), arcname=f"{root_folder}/{doc.name}")
                ti.mode = 0o644
                with doc.open("rb") as fh:
                    tf.addfile(ti, fh)

    size_mb = out_path.stat().st_size / (1024 * 1024)
    print(f"Built desktop archive: {out_path} ({size_mb:.2f} MB)")
    return out_path


def sha256_b64(data: bytes) -> str:
    digest = hashlib.sha256(data).digest()
    return "sha256=" + base64.urlsafe_b64encode(digest).rstrip(b"=").decode("ascii")


def is_unix_executable(rel_path: str) -> bool:
    name = rel_path.rsplit("/", 1)[-1]
    return name in ("VSScope", "vsscope-worker") or name.endswith(".so") or ".so." in name


def write_zip_entry(
    zf: zipfile.ZipFile,
    arcname: str,
    data: bytes,
    executable: bool = False,
) -> tuple[str, str, int]:
    info = zipfile.ZipInfo(arcname)
    info.compress_type = zipfile.ZIP_DEFLATED
    mode = 0o755 if executable else 0o644
    info.external_attr = (0o100000 | mode) << 16
    zf.writestr(info, data)
    return arcname, sha256_b64(data), len(data)


def build_metadata(version: str) -> bytes:
    readme = (ROOT / "README.md").read_text(encoding="utf-8") if (ROOT / "README.md").is_file() else ""
    headers = [
        "Metadata-Version: 2.1",
        "Name: vsscope",
        f"Version: {version}",
        "Summary: Modern VapourSynth script editor, zero-copy Vulkan HDR previewer, and A/B video comparison workbench (PSNR/SSIM/CAMBI, scening, slow.pics) for Windows & Linux",
        "Home-page: https://github.com/frankie1024/VSScope",
        "Project-URL: Repository, https://github.com/frankie1024/VSScope",
        "Project-URL: Releases, https://github.com/frankie1024/VSScope/releases",
        "Project-URL: Issues, https://github.com/frankie1024/VSScope/issues",
        "License: GPL-3.0-only",
        "Keywords: vapoursynth,vsedit,vspreview,vsview,vsjetpack,video,video-encoding,video-comparison,previewer,script-editor,vulkan,hdr,hdr10,dolby-vision,psnr,ssim,cambi,slowpics,bdrip,x265,av1",
        "Classifier: Development Status :: 4 - Beta",
        "Classifier: Environment :: Win32 (MS Windows)",
        "Classifier: Environment :: X11 Applications",
        "Classifier: Intended Audience :: Developers",
        "Classifier: Intended Audience :: End Users/Desktop",
        "Classifier: License :: OSI Approved :: GNU General Public License v3 (GPLv3)",
        "Classifier: Operating System :: Microsoft :: Windows",
        "Classifier: Operating System :: POSIX :: Linux",
        "Classifier: Programming Language :: C#",
        "Classifier: Programming Language :: Python :: 3",
        "Classifier: Programming Language :: Python :: 3.10",
        "Classifier: Programming Language :: Python :: 3.11",
        "Classifier: Programming Language :: Python :: 3.12",
        "Classifier: Programming Language :: Python :: 3.13",
        "Classifier: Programming Language :: Rust",
        "Classifier: Topic :: Multimedia :: Graphics :: Viewers",
        "Classifier: Topic :: Multimedia :: Video",
        "Classifier: Topic :: Multimedia :: Video :: Display",
        "Classifier: Topic :: Software Development :: Quality Assurance",
        "Requires-Python: >=3.10",
        "Provides-Extra: jet",
        "Requires-Dist: vsjetpack; extra == \"jet\"",
        "Description-Content-Type: text/markdown",
        "",
        readme,
    ]
    return "\n".join(headers).encode("utf-8")


def build_wheel(
    version: str,
    plat_tag: str,
    bin_dir: Path,
    out_dir: Path,
) -> Path:
    out_dir.mkdir(parents=True, exist_ok=True)
    wheel_name = f"vsscope-{version}-py3-none-{plat_tag}.whl"
    wheel_path = out_dir / wheel_name
    dist_info = f"vsscope-{version}.dist-info"
    records: list[tuple[str, str, int]] = []

    with zipfile.ZipFile(wheel_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        # 1. Python package sources
        for src in sorted(PY_SRC.rglob("*")):
            if not src.is_file() or "__pycache__" in src.parts or src.suffix == ".pyc":
                continue
            rel = src.relative_to(PY_SRC).as_posix()
            if rel.startswith("bin/"):
                continue
            data = src.read_bytes()
            if rel == "__init__.py":
                patched = re.sub(
                    r'^__version__\s*=\s*"[^"]+"',
                    f'__version__ = "{version}"',
                    data.decode("utf-8"),
                    flags=re.MULTILINE,
                )
                data = patched.encode("utf-8")
            records.append(write_zip_entry(zf, f"vsscope/{rel}", data))

        # 2. Bundled native binaries
        for src in sorted(bin_dir.rglob("*")):
            if not src.is_file():
                continue
            if src.suffix.lower() in (".pdb", ".dbg"):
                continue
            rel = src.relative_to(bin_dir).as_posix()
            arc = f"vsscope/bin/{rel}"
            records.append(write_zip_entry(zf, arc, src.read_bytes(), executable=is_unix_executable(rel)))

        # 3. PEP 427 dist-info
        records.append(write_zip_entry(zf, f"{dist_info}/METADATA", build_metadata(version)))

        wheel_meta = (
            "Wheel-Version: 1.0\n"
            "Generator: vsscope-build-wheel\n"
            "Root-Is-Purelib: false\n"
            f"Tag: py3-none-{plat_tag}\n"
        ).encode("utf-8")
        records.append(write_zip_entry(zf, f"{dist_info}/WHEEL", wheel_meta))

        entry_points = "[console_scripts]\nvsscope = vsscope._cli:main\n".encode("utf-8")
        records.append(write_zip_entry(zf, f"{dist_info}/entry_points.txt", entry_points))

        license_file = ROOT / "LICENSE"
        if license_file.is_file():
            records.append(write_zip_entry(zf, f"{dist_info}/LICENSE", license_file.read_bytes()))

        record_arc = f"{dist_info}/RECORD"
        record_lines = [f"{name},{digest},{size}" for name, digest, size in records]
        record_lines.append(f"{record_arc},,")
        write_zip_entry(zf, record_arc, ("\n".join(record_lines) + "\n").encode("utf-8"))

    size_mb = wheel_path.stat().st_size / (1024 * 1024)
    print(f"Built wheel: {wheel_path} ({size_mb:.2f} MB)")
    return wheel_path


def main() -> int:
    def_rid, def_plat = default_platform_info()
    parser = argparse.ArgumentParser(description="Build self-contained VSScope platform wheel")
    parser.add_argument("--version", default=None, help="Override package version (default: python/pyproject.toml)")
    parser.add_argument("--rid", default=def_rid, help=f".NET RID (default: {def_rid})")
    parser.add_argument("--plat-tag", default=def_plat, help=f"PyPI wheel platform tag (default: {def_plat})")
    parser.add_argument("--out-dir", type=Path, default=ROOT / "dist", help="Output directory for .whl")
    parser.add_argument("--archive-dir", type=Path, default=None, help="Optional output directory for standalone Desktop .zip/.tar.gz archive")
    parser.add_argument("--bin-dir", type=Path, default=None, help="Prebuilt binary dir (skips cargo/dotnet build)")
    parser.add_argument("--framework-dependent", action="store_true", help="Build framework-dependent instead of self-contained")
    args = parser.parse_args()

    raw_version = args.version.lstrip("v") if args.version else read_version()
    pep440_version = to_pep440_version(raw_version)
    semver_version = to_semver_version(raw_version)
    if args.bin_dir is not None:
        build_wheel(pep440_version, args.plat_tag, args.bin_dir, args.out_dir)
        if args.archive_dir is not None:
            build_desktop_archive(semver_version, args.rid, args.bin_dir, args.archive_dir)
        return 0

    with tempfile.TemporaryDirectory(prefix="vsscope_whl_") as tmp:
        stage_bin = Path(tmp) / "bin"
        stage_bin.mkdir(parents=True, exist_ok=True)
        build_binaries(args.rid, stage_bin, semver_version, self_contained=not args.framework_dependent)
        build_wheel(pep440_version, args.plat_tag, stage_bin, args.out_dir)
        if args.archive_dir is not None:
            build_desktop_archive(semver_version, args.rid, stage_bin, args.archive_dir)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
