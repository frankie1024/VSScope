# VSScope

High-performance VapourSynth script editor, WYSIWYG frame-accurate previewer, and A/B comparator built in Rust.

- **Targets:** Windows x64 & Linux x64
- **Architecture:** Rust core engine (`VSScript4` / `VSAPI` / `VSVulkan4`) + GPU-accelerated cross-platform GUI + lightweight launcher/IPC CLI (`vsscope`)
- **Status:** Repository bootstrap & architecture finalization (pre-alpha)

## Planned Capabilities

- **Strict WYSIWYG Frame Preview:** Reference-accurate YUV/RGB/Gray/Alpha display pipeline without unwanted post-processing, physical 1:1 pixel alignment, native 10-bit swapchain output, and opt-in diagnostic views (plane inspection, legal-range alert, separate fields, HDR tone mapping, display filters, pixel/chroma-grid loupe, native bit-exact pipette).
- **Multi-Mode A/B Compare:** Wipe, side-by-side, difference (absolute / signed / heatmap / gain), flicker, temporal & subpixel spatial alignment, comparison basket, smart frame sampling, and deterministic PNG / offline HTML / slow.pics export.
- **Script Workspace:** Multi-tab `.vpy` / `.py` editing, zero-overhead VS plugin introspection, fast Rust Python LSP integration, filter-chain node preview, and instant hot reload.
- **Launcher & IPC CLI (`vsscope`):** Launch and control GUI sessions from terminals, external editors, or FlowEncode (`vsscope script.vpy`, `vsscope preview ...`, `vsscope compare a.mkv b.mkv`, `vsscope ctl ...`).

## License

`GPL-3.0-only` — see [LICENSE](./LICENSE).
