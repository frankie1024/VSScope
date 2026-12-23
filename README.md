# VSScope

High-performance standalone **VapourSynth** script editor, strict WYSIWYG frame-accurate Vulkan previewer, and A/B comparison workbench for **Windows x64** and **Linux x64** (X11 / Wayland).

## Install (Choose One)

| Track | Best For | How to Install / Use |
| --- | --- | --- |
| **Desktop Package** *(GitHub Releases)* | Windows / Linux desktop users, double-click `.vpy` workflow, FlowEncode integration | Download & extract release archive (`.zip` on Windows / `.tar.gz` on Linux) → run `VSScope.exe` or `./VSScope` (enable `.vpy` file association in **Settings** on Windows for one-click Explorer open, no admin required). |
| **PyPI Package** *(Self-Contained Wheel)* | Linux users & Python `venv` / `uv` encoding workflows | `pip install vsscope` (or `uv tool install vsscope`) → run `vsscope` directly from terminal (bundles runtime, zero .NET install needed, auto-inherits active `venv`). |

> Pick one installation method to avoid `PATH` shadowing on Windows.

### VapourSynth & Optional Plugins

- **Required runtime**: [VapourSynth](https://www.vapoursynth.com/) R65+ (**R82** recommended for `VSVulkan4`). Core `pip install vsscope` intentionally keeps zero heavy Python dependencies so it never conflicts with your existing R82 setup.
- **Optional JET Python filters**: `pip install vsscope[jet]` (installs `vsjetpack`).
- **Native C/C++ plugins** (not on PyPI): install common source/filter plugins via `vsrepo`, e.g. `vsrepo install bs lsmas neo_f3kdb`.

## Highlights

- **Dual-Process Zero-Copy Engine**: Native Avalonia UI (.NET 10 + `FluentAvaloniaUI` + `AvaloniaEdit`) paired with an isolated Rust worker hosting a warm `VSCore` (`VSScript4` / `VSAPI 4.3` / `VSVulkan4`). Plugin crashes never freeze the UI or lose unsaved edits.
- **Cross-Vendor Vulkan 1.3+ Pipeline**: `HOST_VISIBLE` staging ring → GPU DMA → `DEVICE_LOCAL` 2D `VkImage` → FP16 compute shader (`Point` / `Bilinear` / `Bicubic` / `Spline36`) → zero-copy external surface presentation (NVIDIA / AMD / Intel) with automatic SHM fallback and strict `≥100%` nearest-neighbor scaling.
- **Strict WYSIWYG & HDR / Alpha**: Dynamic per-frame `_Matrix` / `_Range` / `_ChromaLocation` / `_Transfer` / `_Primaries` / `_SAR` handling across SD BT.601, 1080p SDR BT.709, UHD 4K HDR10 PQ/HLG (`BT.2390` / `Mobius` / `Reinhard` / `Clip` / `Nit Map`), Dolby Vision RPU/P5 detection, 4-mode GPU Alpha, adjustable `ShadowBoost`/`EdgeHighlight` gain, and optional `8×8`–`64×64` macroblock/CTU grid overlay.
- **A/B Comparison & Encoding Tools**: GPU Wipe / Side-by-Side / Difference (Absolute, Signed, Heatmap) / Blink, VRAM Snapshot Pin, spatiotemporal alignment (`ΔB` + subpixel shift + apply to script), worst-frame PSNR scan, bit-exact pipette, pixel loupe, draggable 4-edge crop (`CropRel`/`CropAbs`) + auto-crop + Y/U/V dirty-edge repair, keyframe/scene-cut jump (`Shift+←/→`, `Alt+←/→`), variable playback speed (`0.25×`–`2×`), OGM chapters, scening (`replace_ranges` / Zones / Av1an), smart frame sampling, offline HTML / PNG pack / `slow.pics` export, and per-script session persistence.
- **Fast Editor Intelligence**: Built-in `vsview` & `vspreview` shims, `0–9` instant output switching, filter-chain node flow with sticky node preview (`Shift+F5`) & before/after A/B compare, live in-process Python + `VSAPI` diagnostics, autocomplete (`Ctrl+Space`), real-time parameter signature help, categorized encoding snippets + custom library, bilingual ZH/EN UI, and `F9` encode preflight cleanup (`fe-bridge`).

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

# Build self-contained platform wheel & Desktop archive (Route A)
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
