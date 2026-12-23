# VSScope

High-performance VapourSynth script editor, strict WYSIWYG frame-accurate previewer, and A/B comparison workbench.

## Highlights

- **Dual-Process Zero-Copy Architecture**: Native Avalonia UI (.NET 10 + `FluentAvaloniaUI` + `AvaloniaEdit`) paired with an isolated Rust worker (`vsscope-worker`) hosting a warm `VSCore` (`VSScript4` / `VSAPI 4.3` / `VSVulkan4`). Plugin crashes never freeze the UI or lose unsaved scripts.
- **Modern Cross-Vendor Vulkan 1.3+ Pipeline**: `HOST_VISIBLE` staging buffer → GPU DMA → `DEVICE_LOCAL` 2D `VkImage` → FP16 compute shader (`Point` / `Bilinear` / `Bicubic` / `Spline36` chroma siting) → zero-copy external surface presentation (NVIDIA / AMD / Intel compliant) with automatic SHM fallback.
- **Strict WYSIWYG**: Dynamic per-frame `_Matrix` / `_Range` / `_ChromaLocation` / `_Transfer` / `_Primaries` / `_SAR` handling across SD BT.601, 1080p SDR BT.709, UHD 4K HDR10 PQ/HLG, Dolby Vision RPU/P5 detection, and 8–16bit / FP16 / FP32 formats. All diagnostic overlays and HDR tone-mapping (`BT.2390`, `Mobius`, `Reinhard`, `Clip`, `Nit Map`) default to OFF and display an explicit indicator when active.
- **Comparison & Encoding Workflow**: Zero-copy GPU A/B Wipe / Side-by-Side / Difference (Absolute, Signed, Turbo Heatmap) / Blink with mixed-resolution alignment, VRAM Snapshot Pin (`Pin A`), spatiotemporal alignment (`ΔB` + subpixel shift), worst-frame PSNR scan, bit-exact native pipette, pixel loupe, interactive + auto-detect black-border crop (`std.Crop`), OGM chapter timeline, scening (`replace_ranges` / Zones / Av1an), comparison basket + deterministic `zimg` PNG export, and `F11` fullscreen monitor.
- **Millisecond Editor Intelligence**: Built-in `vsview` & `vspreview` shims, `0–9` instant output switching, `Shift+F5` filter-chain node preview, live in-process Python syntax & `VSAPI` plugin diagnostics, native `VSAPI` autocomplete (`Ctrl+Space`), and plugin browser.
- **Single-Instance CLI & `fe-bridge`**: Lightweight launcher/IPC (`vsscope <script.vpy>`, `vsscope preview <file> --frame N`, `vsscope compare <a> <b>`, `vsscope ctl goto <frame>`) and optional `F9` script cleanup & bridge transfer for FlowEncode.

## Targets

- **Windows x64** and **Linux x64** (X11 / Wayland)

## Build

Prerequisites: Rust toolchain (1.85+ / Edition 2024), .NET 10 SDK, VapourSynth R65+ (R82 recommended for `VSVulkan4`).

```bash
# Build Rust engine & worker
cargo build --release --workspace

# Build & run .NET 10 workbench
dotnet build src/VSScope.slnx -c Release
dotnet run --project src/VSScope.App -c Release
```

## Verify

```bash
cargo clippy --workspace --all-targets -- -D warnings
cargo test --release --workspace
dotnet test src/VSScope.slnx -c Release
```

## Key Shortcuts

| Shortcut | Action |
| --- | --- |
| `F5` | Evaluate & hot-reload preview |
| `Shift+F5` | Preview filter variable at cursor line |
| `F6` | Open or focus separate preview window (from preview: focus editor) |
| `F9` | Clean preview helpers & send to FlowEncode (or copy clean script) |
| `F11` | Toggle fullscreen monitor window |
| `0`–`9` | Switch output slot |
| `Space` / `←` `→` / `Home` `End` | Play/pause & frame navigation |
| `[` / `]` | Previous / next chapter |
| `S` / `B` | Export reference `zimg` PNG / bookmark frame to basket |
| `Ctrl+Space` / `Ctrl+\` | Trigger `VSAPI` autocomplete / toggle split editor |

## License

`GPL-3.0-only` — see [LICENSE](./LICENSE).
