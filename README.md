<div align="center">

<img src="https://raw.githubusercontent.com/frankie1024/VSScope/main/docs/assets/social-preview.jpg" alt="VSScope — Modern VapourSynth IDE & Vulkan HDR Workbench" width="100%" />

# VSScope

**Modern VapourSynth Script Editor, Zero-Copy Vulkan HDR Previewer & A/B Comparison Workbench**

*Crash-isolated Rust `VSCore` engine · Native Avalonia UI · Windows x64 & Linux x64 (X11 / Wayland)*

[![GitHub Release](https://img.shields.io/github/v/release/frankie1024/VSScope?style=flat-square&logo=github&label=Release&color=00B4D8)](https://github.com/frankie1024/VSScope/releases/latest)
[![PyPI](https://img.shields.io/pypi/v/vsscope?style=flat-square&logo=pypi&logoColor=white&label=PyPI&color=8B5CF6)](https://pypi.org/project/vsscope/)
[![PyPI Downloads](https://img.shields.io/pypi/dm/vsscope?style=flat-square&logo=pypi&logoColor=white&label=Downloads&color=6366F1)](https://pypi.org/project/vsscope/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64%20%7C%20Linux%20x64-1E293B?style=flat-square&logo=linux&logoColor=white)](https://github.com/frankie1024/VSScope/releases/latest)
[![Vulkan](https://img.shields.io/badge/Vulkan-1.3%2B%20%7C%20Rust%20%2B%20Avalonia-AC162C?style=flat-square&logo=vulkan&logoColor=white)](#architecture)
[![License](https://img.shields.io/github/license/frankie1024/VSScope?style=flat-square&color=10B981)](https://github.com/frankie1024/VSScope/blob/main/LICENSE)

**English** · [简体中文](https://github.com/frankie1024/VSScope/blob/main/README_zh.md)

[Why VSScope](#-why-vsscope) · [Quick Install](#-quick-install) · [Features](#-features) · [Shortcuts](#%EF%B8%8F-keyboard-shortcuts) · [CLI & API](#-cli--python-api) · [Build](#-build-from-source)

</div>

---

**VSScope** is a standalone, high-performance workbench built for **VapourSynth** filtering, **BDRip / anime / HDR encoding**, and **frame-accurate video quality inspection**. It unifies a modern multi-tab `.vpy` script IDE, a strict direct-output **Vulkan 1.3+** previewer, and a full **A/B comparison & diagnostics suite** (`PSNR`, `SSIM`, `CAMBI`, auto-align, border/artifact diagnosis, scening, and `slow.pics` export) into one fast, zero-dependency-hell desktop app.

---

## ✨ Why VSScope?

Traditional VapourSynth workflows often require juggling a legacy script editor (`vsedit`), a separate Python/Qt previewer (`vspreview` / `vsview`), and external scripts for alignment, metrics, and `slow.pics` uploads. **VSScope** replaces the entire stack with a unified native pipeline:

| Pain Point | How VSScope Solves It |
| --- | --- |
| **Plugin crashes kill your editor & unsaved scripts** | **Dual-process isolation**: the native UI (.NET 10 Avalonia) runs separately from the Rust `VSCore` worker (`VSScript4` / `VSAPI 4.3` / `VSVulkan4`). Crashes never freeze the UI or lose edits; closing a tab aborts evaluations cleanly. |
| **Inaccurate color / washed-out HDR preview** | **Direct-output Vulkan 1.3+ GPU pipeline** with per-frame `_Matrix` / `_Range` / `_Transfer` / `_Primaries` / `_ChromaLocation` / `_SAR` handling, HDR10 PQ/HLG tone mapping (`BT.2390`, `Mobius`, `Reinhard`, `Clip`, `Nit Map`), and Dolby Vision RPU/P5 detection. |
| **Slow, manual A/B comparison & frame alignment** | **GPU-accelerated Wipe, Side-by-Side, Difference (Abs / Signed / Heatmap) & Blink** modes, VRAM Snapshot Pin, hold-`Tab` instant flip, hold-`Z` Dual A\|B pixel loupe, and spatiotemporal **Auto-Align** (`ΔB` + subpixel shift). |
| **Tedious QA, scening & `slow.pics` prep** | Built-in **PSNR / SSIM / CAMBI** worst-frame & banding scanner, 36-frame **border / dirty-edge / combing / aliasing auto-diagnosis**, multi-format **Scening** (`qpfile`, Aegisub, `replace_ranges`, x264/x265/Av1an Zones), and one-click **offline HTML / PNG pack / `slow.pics`** export. |
| **Qt / .NET / Python environment conflicts** | Self-contained **PyPI wheel** (`pip install vsscope`) and portable **Desktop archives** bundle the runtime with zero heavy Python dependencies and auto-inherit your active `venv` / `uv` environment. |

---

## 🚀 Quick Install

Choose **one** installation track *(pick one on Windows to avoid `PATH` shadowing)*:

### Option 1 — PyPI Self-Contained Wheel *(Recommended for `venv` / `uv` / Linux)*

```bash
pip install vsscope
# or with uv:
uv tool install vsscope
```

Run `vsscope` directly from your terminal. The wheel bundles all native binaries — **no .NET SDK or Qt install required** — and automatically inherits your active virtual environment.

### Option 2 — Portable Desktop Package *(Recommended for Windows Explorer & FlowEncode)*

1. Download the latest archive from [**GitHub Releases**](https://github.com/frankie1024/VSScope/releases/latest):
   - **Windows x64**: `VSScope-*-win-x64.zip`
   - **Linux x64**: `VSScope-*-linux-x64.tar.gz`
2. Extract and run `VSScope.exe` (Windows) or `./VSScope` (Linux).
3. *(Optional, Windows)* Enable `.vpy` file association in **Settings** for direct double-click from File Explorer (no admin rights required).

### VapourSynth & Modern Filter Stack (`vsjetpack`)

- **Required runtime**: [VapourSynth](https://www.vapoursynth.com/) R65+ (**R74–R82+** via `pip install vapoursynth` recommended for `VSVulkan4`).
- **Recommended modern filter & source stack**: Modern VapourSynth source indexers and filter suites are distributed on PyPI via **`vsjetpack`** *(replacing legacy `vsrepo`)*:

```bash
pip install "vsscope[jet]"          # VSScope + core vsjetpack
pip install "vsjetpack[source]"     # Source plugins (lsmas, ffms2, bestsource, etc.)
pip install "vsjetpack[full]"       # Full JET filtering suite (denoise, deband, AA, mask, scale, deinterlace)
```

Standalone C/C++ plugins not bundled by `vsjetpack` can be placed in your VapourSynth `plugins` directory as usual.

---

## 🔥 Features

### ⚡ Isolated Engine & Vulkan 1.3+ Direct-Output Preview
- **Cross-Vendor GPU Pipeline**: Works across NVIDIA, AMD, and Intel GPUs with zero-copy external surface presentation and automatic shared-memory fallback.
- **Pixel-Exact Inspection**: Configurable scaling kernel (`Auto` / `Nearest Neighbor` / `Bilinear`), custom zoom `%`, hold-`Z` precision **Pixel Loupe** (with Dual `A|B` split loupe), `8×8`–`64×64` macroblock/CTU grid overlay, and a non-destructive `FrameInfo` HUD overlay.
- **Native-Bit-Depth Plane & Histogram Analysis**: Dynamic YUV/RGB plane isolation, **2×2 GPU Split Planes**, and real-time **Histogram HUD** (Luma / All-Planes, Linear / Log, TV-range clipping statistics).

### 🎨 Color-Accurate HDR, Dolby Vision & Alpha
- **Full Colorimetry Compliance**: Per-frame H.273 / VapourSynth API 4 metadata decoding across SD BT.601, 1080p SDR BT.709, and UHD 4K HDR10 PQ/HLG.
- **Interactive HDR Tone Mapping**: Switch instantly between `BT.2390`, `Mobius`, `Reinhard`, `Clip`, and **`Nit Map`** visualization, with automatic **Dolby Vision RPU / Profile 5** detection.
- **Visual Artifact Helpers**: Adjustable `ShadowBoost` and `EdgeHighlight` gain for exposing dark-scene banding/blocking, plus **4-mode GPU Alpha** inspection.

### 🔍 Pro A/B Comparison, Metrics & Auto-Diagnosis
- **Real-Time GPU Comparison**: **Wipe** (draggable divider), **Side-by-Side**, **Difference** (`Absolute` / `Signed` / `Heatmap`), **Blink**, VRAM **Snapshot Pin**, instant hold-`Tab` A/B flip, and flexible output sync modes (`Frame` / `Time` / `Independent`).
- **Spatiotemporal Auto-Align**: Automatically detects frame offset (`ΔB`) and subpixel spatial shift — apply directly to your script or copy the snippet in one click.
- **Worst-Frame & Banding Scanner**: Run `PSNR` / `SSIM` (A vs B, or against any external video file) and Netflix **`CAMBI`** banding scans with configurable sampling (`30f`–`240f`) to jump straight to problem frames.
- **Interactive Crop & 36-Frame Auto-Diagnosis**: Draggable 4-edge crop (`std.Crop` / `std.CropAbs` with smart upstream crop accumulation) + automatic detection of black bars, variable borders, Y/U/V dirty edge lines, interlacing/combing (`vivtc`/`bwdif` hints), and diagonal aliasing (AA hints).

### 🎬 Chapters, FrameProps, Scening & Comparison Export
- **Semantic FrameProps**: Categorized H.273 / VSAPI 4 frame property viewer with combing and scene-cut highlights.
- **Chapters & Blu-ray Seams**: OGM chapter import/export, automatic MKV/MP4 embedded chapter extraction (`ffprobe`), and Blu-ray `.mpls` PlayItem seam detection.
- **Labeled Scening**: Mark In/Out ranges (`I` / `O`) and import/export directly to **`qpfile`**, **Aegisub keyframes**, **`replace_ranges`**, **x264/x265 Zones**, and **Av1an Zones**.
- **Comparison Basket & `slow.pics`**: Bookmark frames persistently across restarts (even for dragged media or unsaved drafts), auto-sample representative frames, customize naming templates, capture silent PNG snapshots (`S` / `Ctrl+S`), and export to **Offline HTML Comparator**, **PNG Pack**, or **`slow.pics`** directly.

### ✍️ Fast Encoding IDE (`vsview` / `vspreview` Compatible)
- **Drop-In Compatibility**: Built-in `vsview` / `vspreview` shims (`0`–`9` instant output switching) — open existing scripts with zero modification.
- **Filter-Chain Node Strip**: Press `Shift+F5` for sticky intermediate node preview and instant before/after A/B comparison at any stage of your filter chain.
- **Smart Authoring**: Chrome-style multi-tab bar, side-by-side split editor with auto word-wrap, drag-and-drop media/raw streams (`.mkv`, `.mp4`, `.m2ts`, `.avc`, `.hevc`, `.264`, `.265`, `.dgi`, `.d2v`, `.mpls`, images) generating clean encode-ready `.vpy` drafts (`lsmas` → `bs` → `ffms2`).
- **IntelliSense & Ecosystem**: Live `VSAPI` + Python diagnostics, toggleable parameter signature help, third-party package completion / hover docs / `F12` Go to Definition (Jedi or stdlib `importlib`/`inspect`), categorized JET 3.0 snippets & user template library, bilingual **EN / 中文** UI, and Windows `F9` encode preflight + **FlowEncode** handoff.

---

## ⌨️ Keyboard Shortcuts

<details>
<summary><b>Click to expand essential Preview & Editor shortcuts</b></summary>

### Preview Window
| Shortcut | Action |
| --- | --- |
| `F5` / `Ctrl+R` | Reload & re-evaluate script |
| `F6` | Switch focus back to Editor |
| `0`–`9` | Switch active output (or assign Slot A; `Shift+0`–`9` for Slot B in Compare) |
| `Space` | Play / Pause |
| `←` / `→` | Step frame backward / forward |
| `Shift+←` / `Shift+→` | Jump to previous / next keyframe |
| `Alt+←` / `Alt+→` | Jump to previous / next scene cut |
| `[` / `]` | Jump to previous / next chapter *(or zoom Loupe when Loupe is active)* |
| `C` / `Shift+C` | Cycle comparison mode (Wipe / Side-by-Side / Diff / Blink) |
| `Tab` *(hold)* / `X` | Instant A/B flip / Swap Slot A ↔ B |
| `Alt+,` / `Alt+.` | Nudge Slot B frame offset (`-1` / `+1`) |
| `Z` *(hold)* / `Shift+Z` | Temporary / toggle Pixel Loupe (`M` toggles Dual `A\|B` Loupe) |
| `F` / `Alt+F` | Cycle display plane filter / Reset WYSIWYG view |
| `B` | Bookmark current frame to Comparison Basket |
| `I` / `O` | Mark Scene Range In / Out |
| `S` / `Ctrl+S` / `Ctrl+C` | Silent PNG snapshot / Save PNG As / Copy frame to clipboard |
| `Ctrl+0` / `Ctrl+1` / `+` / `-` | Fit to window / 100% (1:1) / Zoom in / Zoom out |
| `H` / `F11` / `F1` | Cycle HUD deck compactness / Fullscreen / Full shortcuts cheat sheet |

### Script Editor
| Shortcut | Action |
| --- | --- |
| `F5` / `Shift+F5` | Evaluate & preview / Sticky preview active filter-chain node |
| `F12` / `Ctrl+Space` | Go to Definition / Trigger IntelliSense completion |
| `Ctrl+\` | Toggle side-by-side split editor |
| `F9` *(Windows)* | Encode preflight & FlowEncode handoff |

</details>

---

## 💻 CLI & Python API

### Command-Line Interface

```bash
vsscope                          # Launch VSScope
vsscope script.vpy [-f 1200]     # Open script / video / image (optional seek to frame 1200)
vsscope a.mkv b.mkv [-f 1200]    # Compare 2+ videos or images directly in GPU Wipe mode
vsscope goto 420                 # Seek running preview window to frame 420
vsscope focus                    # Bring running window to front
```

### Python Helper API

```python
import vsscope

if vsscope.is_preview():
    vsscope.set_output(src, name="Source", index=0)
    vsscope.set_output(filtered, name="Filtered", index=1)
else:
    filtered.set_output(0)
```

*(Scripts using `vsview.set_output(...)` or `vspreview.set_output(...)` also work out of the box.)*

---

## 🏗️ Architecture

```text
┌─────────────────────────────────────┐        IPC + Zero-Copy Surface / SHM        ┌──────────────────────────────────────────┐
│   VSScope.App (.NET 10 / Avalonia)  │ ◄─────────────────────────────────────────► │   vsscope-worker (Rust / Edition 2024)   │
│  • Fluent 2 Multi-Tab Code Editor   │                                             │  • Isolated Warm VSCore (VSAPI 4.3)      │
│  • IntelliSense & Node Chain Strip  │                                             │  • Vulkan 1.3+ Compute / Render Pipeline │
│  • Scening, Basket & Export UI      │                                             │  • HDR Tone Mapping, Metrics & Diagnosis │
└─────────────────────────────────────┘                                             └──────────────────────────────────────────┘
```

---

## 🛠️ Build from Source

**Prerequisites**: Rust `1.85+` (Edition 2024), .NET `10` SDK, VapourSynth `R65+` (`R82` recommended for `VSVulkan4`).

```bash
# Build Rust worker & Avalonia desktop app
cargo build --release --workspace
dotnet build src/VSScope.slnx -c Release
dotnet run --project src/VSScope.App -c Release

# Build self-contained PyPI wheel & portable Desktop archive
python scripts/build_wheel.py --out-dir dist --archive-dir dist-desktop
```

### Verify

```bash
cargo clippy --workspace --all-targets -- -D warnings
cargo test --release --workspace
dotnet test src/VSScope.slnx -c Release
```

---

## 🤝 Contributing & Feedback

Found a bug, have a feature request, or want to share a VapourSynth workflow tip?

- 🐛 Report issues or request features on [**GitHub Issues**](https://github.com/frankie1024/VSScope/issues)
- 💬 Ask questions or share VapourSynth workflows in [**GitHub Discussions**](https://github.com/frankie1024/VSScope/discussions)
- ⭐ If **VSScope** speeds up your encoding or filtering workflow, consider giving the repo a **Star**!

## 📄 License

Licensed under **`GPL-3.0-only`** — see [LICENSE](https://github.com/frankie1024/VSScope/blob/main/LICENSE) for details.
