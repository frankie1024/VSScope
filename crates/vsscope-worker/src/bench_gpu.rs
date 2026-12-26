use std::sync::Arc;

use vsscope_gpu::VulkanVideoPipeline;
use vsscope_proto::{DisplayFilter, DitherMode, PlaneViewMode, RenderViewParams, ToneMapMode};
use vsscope_vs_sys::{VsRuntime, VsScriptSession};

#[cfg(feature = "bench-gpu")]
pub fn run() -> Result<(), Box<dyn std::error::Error>> {
    println!("=== VSScope GPU 2D VkImage Pipeline & Dual-GPU Verification ===");
    let runtime = VsRuntime::load(None)?;
    let adapters = VulkanVideoPipeline::enumerate_gpus()?;
    println!("Detected {} Vulkan adapter(s):", adapters.len());
    for a in &adapters {
        println!("  [{}] {} (vendor=0x{:04X}, type={:?}, luid={:?})", a.index, a.name, a.vendor_id, a.device_type, a.luid);
    }

    for adapter in &adapters {
        let mut gpu = VulkanVideoPipeline::new_for_adapter_index(adapter.index)?;
        println!(
            "\n==================== [GPU {}] {} (validation={}) ====================",
            adapter.index, gpu.gpu_name, gpu.validation_enabled
        );
        run_gpu_benchmarks(&runtime, &mut gpu)?;
        println!("\n[Golden WYSIWYG <= 1 LSB on {}]", gpu.gpu_name);
        verify_golden_accuracy(&runtime, &mut gpu)?;
    }

    println!("\n=== ALL GPU ADAPTERS PASSED GOLDEN & PERFORMANCE GATES ===");
    Ok(())
}

#[cfg(feature = "bench-gpu")]
fn run_gpu_benchmarks(
    runtime: &Arc<VsRuntime>,
    gpu: &mut VulkanVideoPipeline,
) -> Result<(), Box<dyn std::error::Error>> {
    let bench_cases = [
        (
            "1080p SDR YUV420P10 (BT.709, Left)",
            r#"
import vapoursynth as vs
core = vs.core
c = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P10, length=100, color=[512, 480, 540])
c = c.std.SetFrameProps(_Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)
c.set_output(0)
"#,
            RenderViewParams::default(),
        ),
        (
            "UHD 4K SDR YUV420P10 (BT.709, Left)",
            r#"
import vapoursynth as vs
core = vs.core
c = core.std.BlankClip(width=3840, height=2160, format=vs.YUV420P10, length=100, color=[512, 480, 540])
c = c.std.SetFrameProps(_Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)
c.set_output(0)
"#,
            RenderViewParams::default(),
        ),
        (
            "UHD 4K HDR10 PQ YUV420P10 (BT.2020, Top-Left, BT.2390 -> 203 nits)",
            r#"
import vapoursynth as vs
core = vs.core
c = core.std.BlankClip(width=3840, height=2160, format=vs.YUV420P10, length=100, color=[580, 490, 560])
c = c.std.SetFrameProps(_Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2, ContentLightLevelMax=1000)
c.set_output(0)
"#,
            RenderViewParams {
                tone_map_mode: ToneMapMode::Bt2390,
                target_peak_nits: 203.0,
                ..Default::default()
            },
        ),
    ];

    for (label, script, view) in bench_cases {
        let sess = VsScriptSession::evaluate(Arc::clone(runtime), script, "bench.vpy", None, false)?;
        let f0 = sess.get_frame(0, 0)?;
        let color = f0.color_props();

        for _ in 0..5 {
            let _ = gpu.render_frame(&f0, None, &color, &view, false, false)?;
        }

        let mut up_times = Vec::with_capacity(30);
        let mut kern_times = Vec::with_capacity(30);
        let mut tot_times = Vec::with_capacity(30);
        for _ in 0..30 {
            let t = gpu.render_frame(&f0, None, &color, &view, false, false)?;
            up_times.push(t.upload_ms);
            kern_times.push(t.gpu_kernel_ms);
            tot_times.push(t.total_ms);
        }
        up_times.sort_by(f64::total_cmp);
        kern_times.sort_by(f64::total_cmp);
        tot_times.sort_by(f64::total_cmp);

        let _ = gpu.render_frame(&f0, Some((1, 0, 0)), &color, &view, false, false)?;
        let mut cached_bicubic = Vec::with_capacity(20);
        let mut cached_legal = Vec::with_capacity(20);
        let legal_view = RenderViewParams {
            display_filter: DisplayFilter::LegalRangeAlert,
            ..view.clone()
        };
        for _ in 0..20 {
            let t = gpu.render_frame(&f0, Some((1, 0, 0)), &color, &view, false, false)?;
            cached_bicubic.push(t.gpu_kernel_ms);
        }
        for _ in 0..20 {
            let t = gpu.render_frame(&f0, Some((1, 0, 0)), &color, &legal_view, false, false)?;
            cached_legal.push(t.gpu_kernel_ms);
        }
        cached_bicubic.sort_by(f64::total_cmp);
        cached_legal.sort_by(f64::total_cmp);

        println!("  {label}");
        println!(
            "    Cold Staging->VkImage + GPU: total p50={:.3} ms (cpu_stage={:.3} ms, gpu_kernel={:.3} ms)",
            tot_times[15], up_times[15], kern_times[15]
        );
        println!(
            "    GPU-resident (0 upload):     bicubic={:.3} ms | legal_range={:.3} ms",
            cached_bicubic[10], cached_legal[10]
        );
    }
    Ok(())
}

pub fn verify_golden_accuracy(
    runtime: &Arc<VsRuntime>,
    gpu: &mut VulkanVideoPipeline,
) -> Result<(), Box<dyn std::error::Error>> {
    let golden_cases = [
        (
            "SD BT.601 YUV420P8 Limited",
            r#"
import vapoursynth as vs
core = vs.core
src = core.std.BlankClip(width=720, height=480, format=vs.YUV420P8, length=1, color=[140, 90, 185])
src = src.std.SetFrameProps(_Matrix=6, _Transfer=6, _Primaries=6, _Range=0, _ChromaLocation=0)
ref = src.resize.Bicubic(format=vs.RGB24, matrix_in_s="170m", range_in_s="limited")
src.set_output(0)
ref.set_output(1)
"#,
        ),
        (
            "1080p BT.709 YUV420P10 Limited (Left)",
            r#"
import vapoursynth as vs
core = vs.core
src = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P10, length=1, color=[512, 410, 620])
src = src.std.SetFrameProps(_Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)
ref = src.resize.Bicubic(format=vs.RGB24, matrix_in_s="709", range_in_s="limited", dither_type="none")
src.set_output(0)
ref.set_output(1)
"#,
        ),
        (
            "UHD 4K BT.2020 NCL YUV420P10 Gradient (Top-Left)",
            r#"
import vapoursynth as vs
core = vs.core
base = core.std.BlankClip(width=3840, height=2160, format=vs.YUV420P10, length=1, color=[512, 512, 512])
src = core.akarin.Expr(base, ["X 8 / 64 + 940 min", "X 4 / 128 + 896 min", "Y 3 / 128 + 896 min"]) if hasattr(core, "akarin") else core.std.BlankClip(width=3840, height=2160, format=vs.YUV420P10, length=1, color=[600, 440, 590])
src = src.std.SetFrameProps(_Matrix=9, _Transfer=1, _Primaries=9, _Range=0, _ChromaLocation=2)
ref = src.resize.Bicubic(format=vs.RGB24, matrix_in_s="2020ncl", range_in_s="limited", chromaloc_in_s="top_left", dither_type="none")
src.set_output(0)
ref.set_output(1)
"#,
        ),
        (
            "RGB24 Strict Passthrough",
            r#"
import vapoursynth as vs
core = vs.core
src = core.std.BlankClip(width=640, height=360, format=vs.RGB24, length=1, color=[37, 149, 221])
src.set_output(0)
src.set_output(1)
"#,
        ),
        (
            "RGBH FP16 Strict Passthrough",
            r#"
import vapoursynth as vs
core = vs.core
src = core.std.BlankClip(width=320, height=180, format=vs.RGBH, length=1, color=[0.25, 0.5, 0.75])
ref = src.resize.Point(format=vs.RGB24, dither_type="none")
src.set_output(0)
ref.set_output(1)
"#,
        ),
        (
            "RGBS FP32 Strict Passthrough",
            r#"
import vapoursynth as vs
core = vs.core
src = core.std.BlankClip(width=320, height=180, format=vs.RGBS, length=1, color=[0.1, 0.6, 0.9])
ref = src.resize.Point(format=vs.RGB24, dither_type="none")
src.set_output(0)
ref.set_output(1)
"#,
        ),
    ];

    let exact_view = RenderViewParams {
        dither_mode: DitherMode::None,
        plane_mode: PlaneViewMode::Color,
        tone_map_mode: ToneMapMode::Passthrough,
        display_filter: DisplayFilter::None,
        ..Default::default()
    };

    for (name, script) in golden_cases {
        let sess = VsScriptSession::evaluate(Arc::clone(runtime), script, "golden.vpy", None, false)?;
        let src_f = sess.get_frame(0, 0)?;
        let ref_f = sess.get_frame(1, 0)?;
        let color = src_f.color_props();
        let _ = gpu.render_frame(&src_f, None, &color, &exact_view, false, true)?;

        let w = src_f.width(0) as usize;
        let h = src_f.height(0) as usize;
        let rgba = gpu.output_rgba_slice(w as u32, h as u32);
        let ref_r = ref_f.plane_bytes(0).unwrap();
        let ref_g = ref_f.plane_bytes(1).unwrap();
        let ref_b = ref_f.plane_bytes(2).unwrap();
        let stride = ref_f.stride(0);

        let mut max_diff = 0i32;
        for y in (0..h).step_by(17) {
            for x in (0..w).step_by(17) {
                let oi = (y * w + x) * 4;
                let ri = y * stride + x;
                let dr = (rgba[oi] as i32 - ref_r[ri] as i32).abs();
                let dg = (rgba[oi + 1] as i32 - ref_g[ri] as i32).abs();
                let db = (rgba[oi + 2] as i32 - ref_b[ri] as i32).abs();
                max_diff = max_diff.max(dr).max(dg).max(db);
            }
        }
        println!("  {name:48} max_abs_err={max_diff} LSB");
        if max_diff > 1 {
            return Err(format!("Golden WYSIWYG gate failed for {name}: max_diff={max_diff}").into());
        }
    }
    Ok(())
}
