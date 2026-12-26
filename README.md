# VSScope

High-performance standalone **VapourSynth** script editor, strict direct-output Vulkan previewer, and A/B comparison workbench for **Windows x64** and **Linux x64** (X11 / Wayland).

## Install (Choose One)

| Track | Best For | How to Install / Use |
| --- | --- | --- |
| **Desktop Package** *(GitHub Releases)* | Windows / Linux desktop users, double-click `.vpy` workflow, Windows FlowEncode integration | Download & extract the release archive (`VSScope-*-win-x64.zip` on Windows / `VSScope-*-linux-x64.tar.gz` on Linux) → run `VSScope.exe` or `./VSScope` (enable `.vpy` file association in **Settings** on Windows for Explorer double-click, no admin required). |
| **PyPI Package** *(Self-Contained Wheel)* | Linux users & Python `venv` / `uv` encoding workflows | `pip install vsscope` (or `uv tool install vsscope`) → run `vsscope` directly from terminal (bundles runtime, zero .NET install needed, auto-inherits active `venv`). |

> Pick one installation track on Windows to avoid `PATH` shadowing.

### VapourSynth & Filter Ecosystem

- **Required runtime**: [VapourSynth](https://www.vapoursynth.com/) R65+ (**R74–R82+** via `pip install vapoursynth` recommended for `VSVulkan4`). Core `pip install vsscope` intentionally ships with zero heavy Python dependencies so it never conflicts with your existing environment.
- **Recommended modern filter & plugin stack (`vs-jetpack`)**: Modern VapourSynth source indexers and filter packages are distributed directly on PyPI through **`vsjetpack`** (replacing legacy `vsrepo` workflows):
  ```bash
  pip install "vsscope[jet]"          # Installs VSScope + core vsjetpack
  pip install "vsjetpack[source]"     # Source plugins (lsmas, ffms2, bestsource, etc.)
  pip install "vsjetpack[full]"       # Full JET filtering suite (denoise, deband, AA, mask, scale, deinterlace)
  ```
- **Standalone C/C++ plugins**: Additional native plugins not bundled by `vsjetpack` can be dropped directly into your VapourSynth `plugins` directory as usual.

## Highlights

- **Dual-Process Isolated Architecture**: Native Avalonia UI (.NET 10 + `FluentAvaloniaUI` + `AvaloniaEdit`) paired with an isolated Rust worker hosting a warm `VSCore` (`VSScript4` / `VSAPI 4.3` / `VSVulkan4`). Filter crashes or heavy evaluations never freeze the UI or lose unsaved edits, and active evaluations abort cleanly on tab close.
- **Direct-Output Vulkan 1.3+ Preview Pipeline**: Cross-vendor GPU pipeline (NVIDIA / AMD / Intel) with zero-copy external surface presentation, automatic shared-memory fallback, configurable display scaling kernel (`Auto` / `Nearest Neighbor` / `Bilinear`), dynamic YUV/RGB plane inspection (including **2×2 GPU Split Planes**), real-time **native-bit-depth Histogram HUD** (Luma / All-Planes, Linear / Log, TV-range clipping stats), contextual SDR/HDR controls, and a non-destructive temporary `FrameInfo` HUD overlay.
- **Color-Accurate HDR & Alpha**: Per-frame `_Matrix` / `_Range` / `_ChromaLocation` / `_Transfer` / `_Primaries` / `_SAR` handling across SD BT.601, 1080p SDR BT.709, and UHD 4K HDR10 PQ/HLG (`BT.2390` / `Mobius` / `Reinhard` / `Clip` / `Nit Map`), Dolby Vision RPU/P5 detection, 4-mode GPU Alpha inspection, adjustable `ShadowBoost`/`EdgeHighlight` gain, and `8×8`–`64×64` macroblock/CTU grid overlay.
- **A/B Comparison & Quality Diagnostics**:
  - GPU **Wipe** / **Side-by-Side** / **Difference** (Absolute, Signed, Heatmap) / **Blink** + VRAM **Snapshot Pin** + spatiotemporal **Auto-Align** (`ΔB` + subpixel shift + one-click apply to script or copy snippet).
  - **Worst-Frame & Banding Scan**: `PSNR` / `SSIM` (A vs B, including picking an external video) and `CAMBI` banding scan with configurable sample counts (`30f`–`240f`).
  - **Repair & Border Auto-Diagnosis**: Draggable 4-edge crop (`std.Crop`/`std.CropAbs`, with smart upstream crop accumulation) and non-obscuring outer corner guides, plus 36-frame auto-diagnosis for black bars, variable borders, Y/U/V dirty edge lines, interlacing/combing (`vivtc`/`bwdif` recommendation), and diagonal aliasing (AA recommendation).
  - **Chapters, Seams, FrameProps & Scening**: Semantic grouped **FrameProps** (H.273 / VapourSynth API 4 decoding with combing & scene-cut highlights), OGM chapter import/export, automatic MKV/MP4 embedded chapter extraction (`ffprobe`), Blu-ray `.mpls` PlayItem seam detection, and labeled scening with multi-format import/export (`qpfile`, Aegisub keyframes, `replace_ranges`, x264/x265 Zones, Av1an Zones).
  - **Comparison Basket & Snapshots**: Persistent bookmarked frames across restarts (for saved `.vpy`, dragged media, and draft tabs), smart frame sampling, customizable naming rules, offline HTML / PNG pack / `slow.pics` export, silent snapshot templates (`S` / `Ctrl+S`), output sync modes (`Frame` / `Time` / `Independent`), and custom zoom `%`.
- **Fast Encoding Editor**:
  - Chrome-style multi-tab bar, side-by-side split editor with automatic word-wrap, blank new tabs, and drag-and-drop media/raw streams (`.mkv`, `.mp4`, `.m2ts`, `.avc`, `.hevc`, `.264`, `.265`, `.dgi`, `.d2v`, `.mpls`, images) generating minimal encode-ready `.vpy` drafts (`lsmas` → `bs` → `ffms2`).
  - Filter-chain node strip (`Shift+F5` sticky node preview & before/after A/B compare), built-in `vsview`/`vspreview` shims (`0`–`9` instant output switching), live `VSAPI` + Python diagnostics & parameter signature help, third-party Python package completion / hover docs / `F12` Go to Definition (Jedi or stdlib `importlib`/`inspect`), categorized snippets & user template library (auto-migrating legacy FlowEncode libraries on Windows), bilingual ZH/EN UI, and Windows `F9` encode preflight + FlowEncode handoff.

## Minimal CLI

```bash
vsscope                          # Launch VSScope
vsscope script.vpy [-f 1200]     # Open script / video / image (optional seek)
vsscope a.mkv b.mkv [-f 1200]    # Compare 2+ videos or images directly in Wipe mode
vsscope goto 420                 # Seek running preview window to frame 420
vsscope focus                    # Bring running window to front
```

## Build from Source

Prerequisites: Rust toolchain (1.85+ / Edition 2024), .NET 10 SDK, VapourSynth R65+ (R82 recommended for `VSVulkan4`).

```bash
cargo build --release --workspace
dotnet build src/VSScope.slnx -c Release
dotnet run --project src/VSScope.App -c Release

# Build self-contained platform wheel & Desktop archive
python scripts/build_wheel.py --out-dir dist --archive-dir dist-desktop
```

## Verify

```bash
cargo clippy --workspace --all-targets -- -D warnings
cargo test --release --workspace
dotnet test src/VSScope.slnx -c Release
```

## License

`GPL-3.0-only` — see [LICENSE](./LICENSE).
