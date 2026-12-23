# VSScope

High-performance VapourSynth script editor, WYSIWYG frame-accurate previewer, and A/B comparator.

- **Targets:** Windows x64 & Linux x64 (X11 / Wayland)
- **Architecture:** **Avalonia UI (.NET 10, `FluentAvalonia` + `AvaloniaEdit`)** + **Rust dual-process zero-copy engine** (`VSScript4` / `VSAPI` / `VSVulkan4` / Vulkan 1.4) + lightweight launcher/IPC CLI (`vsscope`)
- **Documentation:** [Architecture Specification](./docs/ARCHITECTURE.md)
- **Status:** Architecture finalized — ready for Milestone 0 PoC

## Planned Capabilities

- **Full Input Source Support:** SD (BT.601, SAR, interlaced), 720p/1080p SDR (BT.709, Left chroma), UHD 4K HDR10 PQ / HLG / Dolby Vision (BT.2020, Top-Left chroma, real-time GPU BT.2390 tone mapping, nit false-color map, optional native 10-bit/HDR fullscreen monitor), arbitrary bit depths (`8/10/12/16-bit`, `FP16/FP32`), and mixed-source A/B comparisons.
- **Strict WYSIWYG Frame Preview:** Reference-accurate YUV/RGB/Gray/Alpha display pipeline without unwanted post-processing, 1:1 physical pixel alignment, opt-in diagnostic views (plane inspection, legal-range alert, separate fields, display filters, pixel/chroma-grid loupe, native bit-exact pipette).
- **Multi-Mode A/B Compare & Preprocessing:** Wipe, side-by-side, difference (absolute / signed / heatmap / gain), flicker, multi-output `0–9` instant switching, snapshot pin, temporal & subpixel spatial alignment, interactive crop & scening (`replace_ranges`), comparison basket, smart frame sampling, deterministic PNG / offline HTML / slow.pics export.
- **Script Workspace:** Multi-tab/split `.vpy` / `.py` editing, zero-overhead VS plugin introspection, fast Rust Python LSP (`ty`) + in-process AST diagnostics, filter-chain node preview (`Shift+F5`), zero-flicker hot reload, script/node benchmark, and `vsview` + `vspreview` compatibility.
- **Launcher & IPC CLI (`vsscope`):** Launch and control GUI sessions from terminals, external editors, or FlowEncode (`fe-bridge`).

## License

`GPL-3.0-only` — see [LICENSE](./LICENSE).
