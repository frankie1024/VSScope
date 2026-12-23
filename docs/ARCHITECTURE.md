# VSScope Architecture Specification

> **Status:** Finalized Blueprint (Pre-Milestone 0)  
> **Repository:** `frankie1024/VSScope`  
> **License:** `GPL-3.0-only`  
> **Targets:** Windows x64 & Linux x64 (X11 / Wayland)

---

## 1. Product Positioning & Core Principles

**VSScope** is a standalone, next-generation VapourSynth script editor, frame-accurate WYSIWYG previewer, A/B comparator, and preprocessing workbench. It supersedes the legacy VapourSynth editor/previewer embedded in FlowEncode while enabling clean bidirectional integration (`fe-bridge`) so FlowEncode can eventually drop its ~31k LOC WebView2/Win2D/Python preview subsystem.

### Non-Negotiable Engineering Invariants
1. **Strict WYSIWYG by Default (Zero Unwanted Rendering):**
   - RGB inputs (`RGB24`/`RGB48`/`RGBS`) pass through with **zero color modification**.
   - YUV inputs strictly honor per-frame properties (`_Matrix`, `_Range`, `_ChromaLocation`, `_Transfer`, `_Primaries`, `_FieldBased`, `_SARNum`/`_SARDen`) using IEEE-754 shader math verified against `zimg` (≤ 1 LSB on SDR).
   - 100% zoom maps 1:1 to physical device pixels (`texelFetch`, bypassing fractional OS DPI blur); >100% zoom strictly uses Nearest Neighbor.
   - All diagnostic/enhancement filters (HDR tone mapping, Legal Range Alert, ShadowBoost, Solar, EdgeHighlight, Alpha tint, Difference/Heatmap, Nit False Color) are **OFF by default** and visibly badged when enabled.
   - Pixel pipette always reads raw in-memory `VSFrame` plane bytes (100% native bit depth, bit-exact). PNG / slow.pics exports always use a deterministic reference pipeline (`zimg` / bit-verified CPU path) with zero GPU driver variance.
2. **100× Framework Performance Target:**
   - Eliminate all unnecessary work: no CPU `zimg` YUV→RGB24 for display, no NumPy BGRA interleaving, no 5× frame memory copies, no single-lock A/B serialization, no Python process respawn on script reload, no Chromium/WebView2 memory tax, no Python `jedi-language-server` latency.
3. **Crash Isolation & Zero Data Loss:**
   - Third-party C/C++ VapourSynth plugins can segfault, deadlock, or OOM. The UI/editor process never loads untrusted VapourSynth plugins directly; a persistent `vsscope-worker` process executes `VSScript4`/`VSAPI`/`VSVulkan4` and shares GPU textures zero-copy across process boundaries.
4. **Interactive First (No Bloated Headless Batch CLI):**
   - `vsscope` is a GUI workbench with a thin launcher & single-instance IPC CLI (`vsscope script.vpy`, `vsscope preview ...`, `vsscope compare a.mkv b.mkv`, `vsscope ctl ...`) for terminals, external editors, and FlowEncode.

---

## 2. Finalized Tech Stack

| Layer | Technology | Rationale |
| --- | --- | --- |
| **Desktop GUI Shell** | **Avalonia UI 11+ (.NET 10, `FluentAvalonia` v2)** | Mature, battle-tested Win x64 & Linux x64 (X11/Wayland) framework; native WinUI 3 / Fluent visual polish; zero Airspace issues; high reuse of FlowEncode domain logic & i18n. |
| **Code Editor** | **`AvaloniaEdit`** (native GPU-rendered, 0 WebView2) | Fast native multi-tab/split editor with syntax highlighting, folding, completion/hover popups, and rock-solid CJK IME on Win & Linux (~1/10th the RAM of WebView2 + Monaco). |
| **Core Video Engine & Worker** | **Rust (`vsscope-worker`)** | Direct FFI to `VapourSynth4.h`, `VSScript4.h` (API 4.4), and `VSVulkan4.h`; zero GC stalls; safe multi-threaded `getFrameAsync` scheduling; SIMD/Rayon image analysis. |
| **GPU Video Pipeline** | **Rust + Vulkan 1.4 (`ash`)** | Identical shader & color-science core on Windows & Linux; supports VapourSynth R82 `sgfAllowGPUResident` zero-copy; high-precision FP16 internal processing. |
| **Zero-Copy UI Interop** | **Avalonia `ICompositionGpuInterop`** | Windows: `VK_KHR_external_memory_win32` (`D3D11_TEXTURE` NT `HANDLE` + KeyedMutex/Fence) with strict **GPU LUID matching**.<br>Linux: `VK_KHR_external_memory_fd` (DMA-BUF).<br>Automatic shared-memory fast fallback for VMs/broken drivers. |
| **Optional Native 10-bit / HDR Monitor** | **Dedicated Fullscreen Vulkan 1.4 Window (`VK_EXT_swapchain_colorspace`)** | While Avalonia's Skia compositor outputs 8-bit backbuffers (fed with high-precision FP16 + blue-noise/ordered dithering), pressing `F11` / secondary-monitor mode opens a borderless/fullscreen native Vulkan swapchain (`A2B10G10R10_UNORM` / `R16G16B16A16_SFLOAT` + `HDR10_ST2084_EXT`) with zero Airspace conflict. |
| **Language Intelligence** | **Rust `ruff_python_parser` (in-process) + `ty` LSP + `VSAPI` introspection** | Sub-5 ms AST diagnostics & VS plugin/parameter validation without spawning Python `DiagnosticsWorker` or `jedi-language-server`. |

---

## 3. Comprehensive Input Source Matrix (SD / 1080p / UHD / SDR / HDR)

VSScope must handle every real-world VapourSynth & mastering input seamlessly, including **mixed-source A/B comparisons** (e.g., 1080p SDR BD vs. 2160p UHD HDR10 BD, or 720p descaled clip vs. 1080p source):

### 3.1 Supported Resolutions & Pixel Formats
- **Resolutions:** SD (`480i/p`, `576i/p`), HD (`720p`, `1080i/p`), 2K/DCI, **UHD 4K (`3840×2160`)**, 8K, arbitrary cropped dimensions, and **variable-resolution VapourSynth clips** (`width == 0` / dynamic per-frame geometry).
- **Color Families & Depths:**
  - `YUV420P8 / P10 / P12 / P14 / P16`
  - `YUV422P8 / P10 / P12 / P14 / P16`
  - `YUV444P8 / P10 / P12 / P14 / P16 / PS`
  - `RGB24 / RGB30 / RGB36 / RGB48 / RGBH / RGBS`
  - `GRAY8 / GRAY10 / GRAY12 / GRAY16 / GRAYH / GRAYS`
  - Separate `Alpha` / mask clips of any bit depth or resolution (including `vsview` / `vspreview` `set_output(clip, name, alpha=mask)`).
- **Aspect Ratio & Interlacing:**
  - Toggleable **1:1 Storage Pixels** vs. **SAR-Corrected Display Aspect Ratio** (`_SARNum` / `_SARDen`) for anamorphic SD/DVD sources.
  - Per-frame `_FieldBased` (`0=progressive`, `1=BFF`, `2=TFF`) detection and GPU-side Separate Fields view (no VS graph rebuild).

### 3.2 Dynamic Per-Frame Color Science (SDR & HDR)
Unlike legacy previewers that inspect `frame 0` once and hardcode matrix/range for the entire clip, VSScope reads color metadata **per frame** directly from `VSFrame` props and passes them via uniform buffer to the Vulkan shader:

| Source Type | Matrix / Primaries / Transfer | Chroma Siting (`_ChromaLocation`) | Pipeline Behavior |
| --- | --- | --- | --- |
| **SD (NTSC / PAL)** | BT.601 (`170m` / `470bg`), Limited/Full | `Left (0)` or `Center (1)` | Exact BT.601 coefficients + optional SAR display |
| **HD / 1080p SDR** | BT.709 (`_Matrix=1`, `_Primaries=1`, `_Transfer=1`), Limited/Full | Typically `Left (0)` | Exact BT.709 FP16 pipeline; selectable chroma kernel (`Point` / `Bilinear` / `Bicubic` / `Spline36` + `zimg` ref check) |
| **UHD 4K / 1080p HDR10 (PQ)** | BT.2020 NCL (`_Matrix=9`, `_Primaries=9`, `_Transfer=16 ST.2084`) | **Typically `Top-Left (2)`** (strictly respected — no 0.5px vertical chroma shift!) | 4 instant GPU modes (0 re-decode):<br>1. **Raw PQ Passthrough**<br>2. **Real-Time SDR Tone Map** (`BT.2390 EETF` default, `Spline`, `Mobius`, `Reinhard`, `Clip`; live Target Peak Nits slider 50–1000 nits; reads `MaxCLL`/`MasteringDisplayMaxLuminance`)<br>3. **Nit False-Color Heatmap** (0–100 / 100–400 / 400–1000 / 1000–4000+ nits)<br>4. **Native HDR10 Fullscreen Passthrough** (`VK_COLOR_SPACE_HDR10_ST2084_EXT`) |
| **UHD / Broadcast HLG** | BT.2020 NCL (`_Transfer=18 ARIB STD-B67`) | Per-frame `_ChromaLocation` | Exact HLG OOTF/EOTF GPU inverse + BT.2390 SDR tone map or raw passthrough |
| **Dolby Vision (P5 / P7 / P8)** | P7/P8 HDR10 BL + `_DolbyVisionRPU`; P5 reshaped IPTPQc2 | Per-frame `_ChromaLocation` | Surface DV RPU / L1 metadata in Frame Props & HUD; P7/P8 renders cleanly via HDR10 BL; P5 explicitly detected and badged (never silently displays broken colors without notice) |

### 3.3 Mixed-Source A/B Comparison & Memory Budgeting
- **Per-Slot Independent Pipelines:** Slot A and Slot B maintain independent color/tone-map/subpixel-shift states — e.g., Slot A (`2160p UHD HDR10` with BT.2390 → 203 nits BT.709) can be wipe/diff-compared directly against Slot B (`1080p SDR BT.709`) with automatic resolution alignment (`Fit Larger` / `Fit Smaller` / `1:1`) and frame/time/offset sync.
- **Byte-Budgeted Multi-Output LRU Cache:** Cache capacity is budgeted in **bytes** (e.g., default 1 GB VRAM/RAM cap, user-configurable) indexed by `(output_index, frame_number)` rather than a fixed frame count.
  - 1080p YUV420P10 (~6.2 MB/frame): ~100–150 cached frames across outputs (`0–9` instant switch).
  - UHD 4K YUV420P10 (~24.9 MB/frame): ~30–40 cached frames across outputs without OOM.
  - UHD 4K RGBS (~99.5 MB/frame): bounded safely without starving GPU memory.

---

## 4. System Topology & Process Architecture

```mermaid
flowchart LR
    subgraph UI["Process 1: VSScope (Avalonia UI .NET 10 + NativeAOT/R2R)"]
        Editor["AvaloniaEdit Workspace\n(Multi-tab / Split / Filter Chain Bar\nTemplates / Snippets / CJK IME)"]
        Canvas["Preview Viewport\n(ICompositionGpuInterop Zero-Copy\n+ Optional F11 Native 10-bit/HDR Vulkan Window)"]
        Panels["Workbench Panels\n(Timeline / Scening / Crop / Basket\nFrame Props / Repair Scan / Benchmark)"]
        Bridge["CLI Launcher & FlowEncode fe-bridge\n(Named Pipe / Unix Socket)"]
    end

    subgraph Worker["Process 2: vsscope-worker (Persistent Rust Engine)"]
        VS["VSScript4 + VSAPI\n(Persistent Python Interpreter\nvsview + vspreview Shims, Reload <8ms)"]
        VSVK["VSVulkan4 Interop\n(R82 sgfAllowGPUResident Zero-Download)"]
        GPU["Vulkan 1.4 Pipeline\n(LUID-Matched Device\nFP16 WYSIWYG + HDR BT.2390 + A/B + Loupe\nExternal Memory Export)"]
        Cache["Byte-Budgeted Multi-Output LRU Cache\n(Raw VSFrame Pointers + GPU Slots\nLatest-Wins Coalescing)"]
        Analysis["Rust SIMD/Rayon Engine\n(Temporal/Spatial Align, Auto-Crop, Repair Scan\nWorst-Frame Scan, Deterministic PNG Export)"]
        LSP["Rust Language Core\n(ruff_python_parser Diagnostics\nVSAPI Introspection + ty LSP Proxy)"]
    end

    Editor <-->|"Binary IPC (rkyv/msgpack)"| LSP
    Editor <-->|"Eval / Hot-Reload / Node Preview"| VS
    Panels <-->|"Frame Request / Pipette / Scan / Kill-Restart"| Cache
    VS --> VSVK
    VS --> Cache
    VSVK --> GPU
    Cache -->|"1x Raw Plane Upload (No CPU YUV->RGB)"| GPU
    GPU -->|"Win32 NT HANDLE + KeyedMutex\nLinux DMA-BUF fd\n(0 CPU Frame Copies!)"| Canvas
    Bridge <-->|"F9 Send to Encode / Weak-Frame Jump / Env Sync"| FE["FlowEncode"]
```

---

## 5. JET / Doom9 Encoding Workflow Parity & Upgrades

Beyond 100% parity with FlowEncode's current VS workspace/previewer, VSScope natively integrates key JET & Doom9 workflows:
1. **`vsview` + `vspreview` Dual Shim:** Supports `set_output(clip, "Name", alpha=mask)` and `is_preview()` cleanly without affecting `vspipe`.
2. **Multi-Output `0–9` Instant Switch + `Shift+F5` Cursor Node Preview:** Multi-slot `(output_idx, frame_num)` cache enables 0 ms toggling across filter stages (`src` → `crop` → `descale` → `denoise` → `deband` → `aa`).
3. **Zero-Flicker Hot Reload + Snapshot Pin:** Retains previous frame on screen until the reloaded frame finishes, then atomically swaps; one hotkey pins the pre-edit frame in VRAM as Slot A to wipe-compare parameter tweaks without duplicating script code.
4. **Interactive Crop & Scening / Range Tooling:** Draggable crop overlay with YUV420/422 subsampling parity checks and one-click `std.Crop(...)` insertion; scene/range markers supporting WWXD/SCXVID keyframes, chapters, Av1an scenes JSON, and one-click `replace_ranges(...)` code generation.
5. **Heavy-Filter Resilience (`QTGMC` / `BM3D` / `vs-mlrt`):** Latest-Wins request coalescing, live decode status indicator, and one-click `vsscope-worker` reset that never freezes the UI or loses unsaved scripts.
6. **Script & Per-Node Benchmark:** Direct `VSAPI` multi-threaded throughput benchmark (matching `vspipe -p`) plus optional per-node timing breakdown to locate bottleneck filters.
7. **FlowEncode `fe-bridge` Integration:** Once VSScope reaches full parity, FlowEncode can remove its ~31k LOC built-in VS editor/previewer, WebView2/Monaco, and Win2D dependencies, communicating with VSScope as a sidecar over a Named Pipe.

---

## 6. Repository Layout

```text
d:\codex\VSScope\
├── Cargo.toml                         # Rust workspace (edition 2024)
├── crates/
│   ├── vsscope-proto/                 # UI <-> Worker binary protocol & FE bridge schema
│   ├── vsscope-vs-sys/                # Dynamic loader for VapourSynth4 / VSScript4 (4.4) / VSVulkan4
│   ├── vsscope-gpu/                   # Vulkan 1.4 WYSIWYG + HDR + A/B + Loupe + External Memory export
│   ├── vsscope-analysis/              # SIMD/Rayon align, crop, repair scan, worst-frame, deterministic PNG
│   ├── vsscope-lsp/                   # In-process ruff_python_parser diagnostics + VSAPI index + ty LSP
│   └── vsscope-worker/                # Persistent worker executable
├── shaders/                           # GLSL/WGSL compiled to SPIR-V
├── src/                               # Avalonia UI (.NET 10) solution
│   ├── VSScope.slnx
│   ├── VSScope.Core/                  # Platform-neutral ViewModels, state, IPC client, i18n
│   ├── VSScope.App/                   # Avalonia UI (FluentAvalonia + AvaloniaEdit + GpuInterop viewport)
│   └── VSScope.Tests/                 # Golden WYSIWYG tests, IPC tests, ViewModel tests
├── docs/
│   └── ARCHITECTURE.md
└── scripts/                           # Build, shader compile, benchmark, and CI verification scripts
```

---

## 7. Milestone 0: Performance & Correctness Verification Gate

Before building full UI panels, Milestone 0 proves every risky architectural assumption with real numbers on local hardware (Intel Core Ultra 7 265K + AMD RX 6700 XT + VapourSynth R82):

1. **Toolchain & Skeleton:** Install Rust (`rustup`), scaffold Cargo workspace + Avalonia .NET 10 app with `TrimmerRoots.xml`.
2. **Dynamic VS R82 Loader (`vsscope-vs-sys`):** Load `vsscript.dll` / `libvapoursynth.dll`, test persistent `evaluateBuffer` hot reload (< 8 ms target vs. 240–319 ms baseline).
3. **Dual-GPU LUID Match + Zero-Copy Interop:** Worker Vulkan 1.4 pipeline renders **1080p SDR (BT.709, Left)**, **UHD 4K HDR10 (BT.2020 PQ, Top-Left, BT.2390 Tone Map)**, and **SD (BT.601, SAR)** into shared external memory → Avalonia `ICompositionGpuInterop` displays at 0 CPU frame copies.
4. **Hard Acceptance Gates:**
   - 4K YUV420P10 framework latency: **< 2.0 ms** (cold CPU plane upload) / **< 0.4 ms** (cached/GPU-resident) vs. FlowEncode's **36.3 ms** baseline.
   - 4K HDR target-nits / LegalRange / plane-mode toggle: **< 0.2 ms** vs. FlowEncode's **15–112 ms** baseline.
   - Golden pixel accuracy vs. `zimg` across SD BT.601, 1080p BT.709 (Left), UHD 4K BT.2020 (Top-Left), RGB24/RGBS: **≤ 1 LSB**.
   - Worker crash test (`SIGSEGV` / `abort` inside worker): UI stays alive with 0 lost editor text and recovers cleanly.
   - `dotnet publish -c Release` succeeds cleanly with `FluentAvalonia` + `AvaloniaEdit`.
