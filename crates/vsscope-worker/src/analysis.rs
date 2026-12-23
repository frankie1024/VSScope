use vsscope_proto::{SampleTarget, SampledComparisonFrame, WorstFrameEntry};
use vsscope_vs_sys::ffi::{ST_FLOAT, ST_INTEGER};
use vsscope_vs_sys::{VsError, VsFrameRef, VsScriptSession};

pub struct SampleComparisonOutput {
    pub probed_count: u32,
    pub frames: Vec<SampledComparisonFrame>,
}

pub struct WorstScanOutput {
    pub sampled_frames: u32,
    pub avg_psnr_db: f64,
    pub worst: Vec<WorstFrameEntry>,
}

pub struct AlignOutput {
    pub frame_offset_b: i32,
    pub shift_x: f32,
    pub shift_y: f32,
    pub mae_before: f64,
    pub mae_after: f64,
}

/// Scans evenly spaced overlapping frames between Output A and Output B on Plane 0 (0..255 scale)
/// and returns the lowest-PSNR / highest-MAE frames for rapid visual quality inspection.
pub fn scan_worst_frames(
    session: &VsScriptSession,
    output_a: i32,
    output_b: i32,
    offset_b: i32,
    sample_count: u32,
    top_k: u32,
) -> Result<WorstScanOutput, VsError> {
    let outputs = session.outputs();
    let out_a = outputs
        .iter()
        .find(|o| o.index == output_a)
        .ok_or(VsError::OutputNotFound(output_a))?;
    let out_b = outputs
        .iter()
        .find(|o| o.index == output_b)
        .ok_or(VsError::OutputNotFound(output_b))?;

    if out_a.num_frames == 0 || out_b.num_frames == 0 {
        return Ok(WorstScanOutput {
            sampled_frames: 0,
            avg_psnr_db: 0.0,
            worst: Vec::new(),
        });
    }

    let min_a = (-i64::from(offset_b)).max(0);
    let max_a_from_b = (out_b.num_frames as i64 - 1 - i64::from(offset_b)).max(-1);
    if max_a_from_b < min_a || min_a >= out_a.num_frames as i64 {
        return Ok(WorstScanOutput {
            sampled_frames: 0,
            avg_psnr_db: 0.0,
            worst: Vec::new(),
        });
    }
    let min_a = min_a as u32;
    let max_a = (out_a.num_frames - 1).min(max_a_from_b as u32);
    let span = max_a - min_a;
    let total_valid = span + 1;
    let count = sample_count.clamp(1, 240).min(total_valid);

    let mut entries = Vec::with_capacity(count as usize);
    let mut psnr_sum = 0.0f64;

    for i in 0..count {
        let frame_a = if count == 1 {
            min_a + span / 2
        } else {
            min_a + ((span as u64 * i as u64) / (count as u64 - 1)) as u32
        };
        let frame_b = (frame_a as i64 + offset_b as i64) as u32;
        let fa = session.get_frame(output_a, frame_a)?;
        let fb = session.get_frame(output_b, frame_b)?;
        let (psnr_db, mae, max_diff) = compare_plane0_metrics(&fa, &fb);
        psnr_sum += psnr_db;
        entries.push(WorstFrameEntry {
            frame_a,
            frame_b,
            psnr_db,
            mae,
            max_diff,
        });
    }

    entries.sort_by(|a, b| {
        a.psnr_db
            .total_cmp(&b.psnr_db)
            .then_with(|| b.mae.total_cmp(&a.mae))
    });
    entries.truncate(top_k.clamp(1, 30) as usize);

    Ok(WorstScanOutput {
        sampled_frames: count,
        avg_psnr_db: if count > 0 {
            psnr_sum / count as f64
        } else {
            0.0
        },
        worst: entries,
    })
}

/// Estimates temporal frame offset (ΔB) and fractional spatial shift (dx, dy) so B(x+dx, y+dy) matches A(x, y).
pub fn align_clips(
    session: &VsScriptSession,
    output_a: i32,
    output_b: i32,
    frame_a: u32,
    max_temporal_offset: i32,
    max_spatial_shift: i32,
) -> Result<AlignOutput, VsError> {
    let outputs = session.outputs();
    let out_a = outputs
        .iter()
        .find(|o| o.index == output_a)
        .ok_or(VsError::OutputNotFound(output_a))?;
    let out_b = outputs
        .iter()
        .find(|o| o.index == output_b)
        .ok_or(VsError::OutputNotFound(output_b))?;

    if out_a.num_frames == 0 || out_b.num_frames == 0 {
        return Ok(AlignOutput {
            frame_offset_b: 0,
            shift_x: 0.0,
            shift_y: 0.0,
            mae_before: 0.0,
            mae_after: 0.0,
        });
    }

    let fa_idx = frame_a.min(out_a.num_frames - 1);
    let fa = session.get_frame(output_a, fa_idx)?;
    let max_dt = max_temporal_offset.clamp(0, 30);
    let max_sp = max_spatial_shift.clamp(0, 16);

    let mut best_dt = 0i32;
    let mut best_dt_mae = f64::INFINITY;

    for dt in -max_dt..=max_dt {
        let fb_i64 = fa_idx as i64 + dt as i64;
        if fb_i64 < 0 || fb_i64 >= out_b.num_frames as i64 {
            continue;
        }
        let fb = session.get_frame(output_b, fb_i64 as u32)?;
        let mae = shifted_plane0_mae(&fa, &fb, 0, 0, max_sp, 4);
        if mae < best_dt_mae - 1e-6 || ((mae - best_dt_mae).abs() <= 1e-6 && dt.abs() < best_dt.abs()) {
            best_dt_mae = mae;
            best_dt = dt;
        }
    }

    let best_fb_idx = (fa_idx as i64 + best_dt as i64).clamp(0, out_b.num_frames as i64 - 1) as u32;
    let fb_best = session.get_frame(output_b, best_fb_idx)?;
    // Measure mae_before on the exact same spatial grid as mae_after (step_mul=2).
    let mae_before = if fa_idx < out_b.num_frames {
        if best_dt == 0 {
            shifted_plane0_mae(&fa, &fb_best, 0, 0, max_sp, 2)
        } else if let Ok(fb0) = session.get_frame(output_b, fa_idx) {
            shifted_plane0_mae(&fa, &fb0, 0, 0, max_sp, 2)
        } else {
            shifted_plane0_mae(&fa, &fb_best, 0, 0, max_sp, 2)
        }
    } else {
        shifted_plane0_mae(&fa, &fb_best, 0, 0, max_sp, 2)
    };

    let mut best_dx = 0i32;
    let mut best_dy = 0i32;
    let mut best_sp_mae = f64::INFINITY;

    for dy in -max_sp..=max_sp {
        for dx in -max_sp..=max_sp {
            let mae = shifted_plane0_mae(&fa, &fb_best, dx, dy, max_sp, 2);
            if mae < best_sp_mae - 1e-6
                || ((mae - best_sp_mae).abs() <= 1e-6 && (dx.abs() + dy.abs()) < (best_dx.abs() + best_dy.abs()))
            {
                best_sp_mae = mae;
                best_dx = dx;
                best_dy = dy;
            }
        }
    }

    let mut shift_x = best_dx as f32;
    let mut shift_y = best_dy as f32;
    if max_sp > 0 && best_sp_mae.is_finite() && best_sp_mae > 1e-4 {
        let sub_margin = max_sp + 1;
        let ec = shifted_plane0_mae(&fa, &fb_best, best_dx, best_dy, sub_margin, 2);
        let ex_m = shifted_plane0_mae(&fa, &fb_best, best_dx - 1, best_dy, sub_margin, 2);
        let ex_p = shifted_plane0_mae(&fa, &fb_best, best_dx + 1, best_dy, sub_margin, 2);
        if ec.is_finite() && ex_m.is_finite() && ex_p.is_finite() {
            shift_x += parabolic_subpixel(ex_m, ec, ex_p);
        }

        let ey_m = shifted_plane0_mae(&fa, &fb_best, best_dx, best_dy - 1, sub_margin, 2);
        let ey_p = shifted_plane0_mae(&fa, &fb_best, best_dx, best_dy + 1, sub_margin, 2);
        if ec.is_finite() && ey_m.is_finite() && ey_p.is_finite() {
            shift_y += parabolic_subpixel(ey_m, ec, ey_p);
        }
    }

    Ok(AlignOutput {
        frame_offset_b: best_dt,
        shift_x: (shift_x * 100.0).round() / 100.0,
        shift_y: (shift_y * 100.0).round() / 100.0,
        mae_before: sanitize_f64(mae_before),
        mae_after: sanitize_f64(best_sp_mae),
    })
}

#[allow(clippy::too_many_arguments)]
pub fn sample_comparison_frames(
    session: &VsScriptSession,
    primary_output: i32,
    targets: &[SampleTarget],
    start_frame: u32,
    end_frame: u32,
    normal_count: u32,
    dark_count: u32,
    light_count: u32,
    picture_types: &[String],
    require_same_pict_type: bool,
    skip_combed: bool,
) -> Result<SampleComparisonOutput, VsError> {
    let outputs = session.outputs();
    let primary = outputs
        .iter()
        .find(|o| o.index == primary_output)
        .ok_or(VsError::OutputNotFound(primary_output))?;
    if primary.num_frames == 0 {
        return Ok(SampleComparisonOutput {
            probed_count: 0,
            frames: Vec::new(),
        });
    }

    let want_normal = normal_count.min(60) as usize;
    let want_dark = dark_count.min(60) as usize;
    let want_light = light_count.min(60) as usize;
    let total_want = want_normal + want_dark + want_light;
    if total_want == 0 {
        return Ok(SampleComparisonOutput {
            probed_count: 0,
            frames: Vec::new(),
        });
    }

    let lo = start_frame.min(primary.num_frames - 1);
    let hi = end_frame.min(primary.num_frames - 1).max(lo);
    let span = hi - lo + 1;
    let allowed_types: Vec<String> = picture_types
        .iter()
        .map(|s| s.trim().to_ascii_uppercase())
        .filter(|s| !s.is_empty())
        .collect();

    let effective_targets: Vec<SampleTarget> = if targets.is_empty() {
        vec![SampleTarget {
            output_index: primary_output,
            frame_offset: 0,
        }]
    } else {
        targets.to_vec()
    };

    let max_probes = ((total_want * 10).clamp(24, 240) as u32).min(span);
    let mut probed = 0u32;
    let mut normal_picked = Vec::with_capacity(want_normal);
    let mut dark_picked = Vec::with_capacity(want_dark);
    let mut light_picked = Vec::with_capacity(want_light);
    let mut overflow = Vec::new();

    for i in 0..max_probes {
        let frame_num = if max_probes == 1 {
            lo + (hi - lo) / 2
        } else {
            lo + (((hi - lo) as u64 * i as u64) / (max_probes as u64 - 1)) as u32
        };

        let primary_frame = session.get_frame(primary_output, frame_num)?;
        probed += 1;

        if skip_combed && primary_frame.is_combed() {
            continue;
        }

        let primary_pict = primary_frame
            .color_props()
            .pict_type
            .map(|s| s.trim().to_ascii_uppercase());

        if !allowed_types.is_empty()
            && let Some(ref pt) = primary_pict
            && !allowed_types.contains(pt)
        {
            continue;
        }

        let mut target_ok = true;
        if effective_targets.len() > 1 && (require_same_pict_type || skip_combed) {
            for t in &effective_targets {
                if t.output_index == primary_output && t.frame_offset == 0 {
                    continue;
                }
                let Some(out_desc) = outputs.iter().find(|o| o.index == t.output_index) else {
                    continue;
                };
                if out_desc.num_frames == 0 {
                    target_ok = false;
                    break;
                }
                let tf = (frame_num as i64 + t.frame_offset as i64)
                    .clamp(0, out_desc.num_frames as i64 - 1) as u32;
                let other = session.get_frame(t.output_index, tf)?;
                if skip_combed && other.is_combed() {
                    target_ok = false;
                    break;
                }
                if require_same_pict_type
                    && let (Some(p0), Some(p1)) = (
                        primary_pict.as_deref(),
                        other.color_props().pict_type.as_deref(),
                    )
                    && !p0.eq_ignore_ascii_case(p1.trim())
                {
                    target_ok = false;
                    break;
                }
            }
        }
        if !target_ok {
            continue;
        }

        let luma = mean_plane0_norm(&primary_frame);
        let category = if luma < 0.28 {
            "dark"
        } else if luma > 0.72 {
            "light"
        } else {
            "normal"
        };
        let entry = SampledComparisonFrame {
            frame_number: frame_num,
            category: category.to_string(),
            pict_type: primary_pict,
            avg_luma: (luma * 1000.0).round() / 1000.0,
        };

        match category {
            "dark" if dark_picked.len() < want_dark => dark_picked.push(entry),
            "light" if light_picked.len() < want_light => light_picked.push(entry),
            "normal" if normal_picked.len() < want_normal => normal_picked.push(entry),
            _ => overflow.push(entry),
        }

        if normal_picked.len() >= want_normal
            && dark_picked.len() >= want_dark
            && light_picked.len() >= want_light
        {
            break;
        }
    }

    // Fill any unmet dark/light/normal quotas with closest-luma candidates from overflow.
    if dark_picked.len() < want_dark && !overflow.is_empty() {
        overflow.sort_by(|a, b| a.avg_luma.total_cmp(&b.avg_luma));
        let need = (want_dark - dark_picked.len()).min(overflow.len());
        for mut e in overflow.drain(..need) {
            e.category = "dark".to_string();
            dark_picked.push(e);
        }
    }
    if light_picked.len() < want_light && !overflow.is_empty() {
        overflow.sort_by(|a, b| b.avg_luma.total_cmp(&a.avg_luma));
        let need = (want_light - light_picked.len()).min(overflow.len());
        for mut e in overflow.drain(..need) {
            e.category = "light".to_string();
            light_picked.push(e);
        }
    }
    if normal_picked.len() < want_normal && !overflow.is_empty() {
        overflow.sort_by(|a, b| (a.avg_luma - 0.5).abs().total_cmp(&(b.avg_luma - 0.5).abs()));
        let need = (want_normal - normal_picked.len()).min(overflow.len());
        for mut e in overflow.drain(..need) {
            e.category = "normal".to_string();
            normal_picked.push(e);
        }
    }

    let mut frames = Vec::with_capacity(total_want);
    frames.extend(normal_picked);
    frames.extend(dark_picked);
    frames.extend(light_picked);
    frames.sort_by_key(|f| f.frame_number);
    frames.dedup_by_key(|f| f.frame_number);

    Ok(SampleComparisonOutput {
        probed_count: probed,
        frames,
    })
}

fn mean_plane0_norm(frame: &VsFrameRef) -> f64 {
    let Some(view) = Plane0View::from_frame(frame) else {
        return 0.5;
    };
    if view.w == 0 || view.h == 0 {
        return 0.5;
    }
    let step_x = (view.w / 96).max(1);
    let step_y = (view.h / 54).max(1);
    let mut sum = 0.0f64;
    let mut n = 0u64;
    let mut y = 0;
    while y < view.h {
        let mut x = 0;
        while x < view.w {
            sum += view.read_255(x, y);
            n += 1;
            x += step_x;
        }
        y += step_y;
    }
    if n == 0 {
        0.5
    } else {
        (sum / (n as f64 * 255.0)).clamp(0.0, 1.0)
    }
}

fn parabolic_subpixel(e_minus: f64, e_center: f64, e_plus: f64) -> f32 {
    let denom = e_minus - 2.0 * e_center + e_plus;
    if denom <= 1e-6 {
        return 0.0;
    }
    (0.5 * (e_minus - e_plus) / denom).clamp(-0.5, 0.5) as f32
}

struct Plane0View<'a> {
    bytes: &'a [u8],
    stride: usize,
    w: usize,
    h: usize,
    sample_type: i32,
    bytes_per_sample: usize,
    scale_to_255: f64,
}

impl<'a> Plane0View<'a> {
    fn from_frame(frame: &'a VsFrameRef) -> Option<Self> {
        let fmt = frame.format();
        let bytes = frame.plane_bytes(0)?;
        let scale_to_255 = if fmt.sampleType == ST_FLOAT {
            255.0
        } else {
            let max_val = ((1u64 << fmt.bitsPerSample.clamp(8, 16)) - 1) as f64;
            255.0 / max_val
        };
        Some(Self {
            bytes,
            stride: frame.stride(0),
            w: frame.width(0) as usize,
            h: frame.height(0) as usize,
            sample_type: fmt.sampleType,
            bytes_per_sample: fmt.bytesPerSample as usize,
            scale_to_255,
        })
    }

    #[inline]
    fn read_255(&self, x: usize, y: usize) -> f64 {
        let off = y * self.stride + x * self.bytes_per_sample;
        let raw = match (self.sample_type, self.bytes_per_sample) {
            (ST_INTEGER, 1) => self.bytes.get(off).copied().unwrap_or(0) as f64,
            (ST_INTEGER, 2) if off + 2 <= self.bytes.len() => {
                u16::from_le_bytes([self.bytes[off], self.bytes[off + 1]]) as f64
            }
            (ST_FLOAT, 2) if off + 2 <= self.bytes.len() => {
                let v = vsscope_vs_sys::f16_to_f64(u16::from_le_bytes([self.bytes[off], self.bytes[off + 1]]));
                if v.is_finite() { v.clamp(0.0, 1.0) } else { 0.0 }
            }
            (ST_FLOAT, 4) if off + 4 <= self.bytes.len() => {
                let v = f32::from_le_bytes([
                    self.bytes[off],
                    self.bytes[off + 1],
                    self.bytes[off + 2],
                    self.bytes[off + 3],
                ]) as f64;
                if v.is_finite() { v.clamp(0.0, 1.0) } else { 0.0 }
            }
            _ => 0.0,
        };
        raw * self.scale_to_255
    }
}

fn compare_plane0_metrics(fa: &VsFrameRef, fb: &VsFrameRef) -> (f64, f64, f64) {
    let (Some(a), Some(b)) = (Plane0View::from_frame(fa), Plane0View::from_frame(fb)) else {
        return (0.0, 0.0, 0.0);
    };
    if a.w == 0 || a.h == 0 || b.w == 0 || b.h == 0 {
        return (0.0, 0.0, 0.0);
    }

    let step_x = (a.w / 320).max(1);
    let step_y = (a.h / 180).max(1);
    let same_dims = a.w == b.w && a.h == b.h;
    let scale_x = b.w as f64 / a.w as f64;
    let scale_y = b.h as f64 / a.h as f64;

    let mut sum_abs = 0.0f64;
    let mut sum_sq = 0.0f64;
    let mut max_diff = 0.0f64;
    let mut n = 0u64;

    let mut y = 0;
    while y < a.h {
        let by = if same_dims {
            y
        } else {
            ((y as f64 * scale_y) as usize).min(b.h - 1)
        };
        let mut x = 0;
        while x < a.w {
            let bx = if same_dims {
                x
            } else {
                ((x as f64 * scale_x) as usize).min(b.w - 1)
            };
            let d = (a.read_255(x, y) - b.read_255(bx, by)).abs();
            sum_abs += d;
            sum_sq += d * d;
            if d > max_diff {
                max_diff = d;
            }
            n += 1;
            x += step_x;
        }
        y += step_y;
    }

    if n == 0 {
        return (99.99, 0.0, 0.0);
    }
    let mae = sum_abs / n as f64;
    let mse = sum_sq / n as f64;
    let psnr = if mse <= 1e-12 {
        99.99
    } else {
        (10.0 * (255.0 * 255.0 / mse).log10()).min(99.99)
    };
    (psnr, mae, max_diff)
}

fn shifted_plane0_mae(
    fa: &VsFrameRef,
    fb: &VsFrameRef,
    dx: i32,
    dy: i32,
    margin: i32,
    step_mul: usize,
) -> f64 {
    let (Some(a), Some(b)) = (Plane0View::from_frame(fa), Plane0View::from_frame(fb)) else {
        return f64::INFINITY;
    };
    if a.w == 0 || a.h == 0 || b.w == 0 || b.h == 0 {
        return f64::INFINITY;
    }
    let same_dims = a.w == b.w && a.h == b.h;
    let scale_x = b.w as f64 / a.w as f64;
    let scale_y = b.h as f64 / a.h as f64;
    let pad_x = (margin.max(0) as usize).max(a.w / 16);
    let pad_y = (margin.max(0) as usize).max(a.h / 16);
    if a.w <= pad_x * 2 + 2 || a.h <= pad_y * 2 + 2 {
        return compare_plane0_metrics(fa, fb).1;
    }

    let step_x = ((a.w / 160).max(1) * step_mul).max(1);
    let step_y = ((a.h / 90).max(1) * step_mul).max(1);
    let mut sum = 0.0f64;
    let mut n = 0u64;

    let mut y = pad_y;
    while y < a.h - pad_y {
        let base_by = if same_dims { y as isize } else { (y as f64 * scale_y) as isize };
        let by = (base_by + dy as isize).clamp(0, b.h as isize - 1) as usize;
        let mut x = pad_x;
        while x < a.w - pad_x {
            let base_bx = if same_dims { x as isize } else { (x as f64 * scale_x) as isize };
            let bx = (base_bx + dx as isize).clamp(0, b.w as isize - 1) as usize;
            sum += (a.read_255(x, y) - b.read_255(bx, by)).abs();
            n += 1;
            x += step_x;
        }
        y += step_y;
    }
    if n == 0 { f64::INFINITY } else { sum / n as f64 }
}

pub struct MarkerSearchOutput {
    pub frame_number: Option<u32>,
    pub label: Option<String>,
    pub scanned_frames: u32,
}

pub fn find_next_marker(
    session: &VsScriptSession,
    output_index: i32,
    start_frame: u32,
    direction: i32,
    mode: &str,
    max_scan: u32,
) -> Result<MarkerSearchOutput, VsError> {
    let outputs = session.outputs();
    let out = outputs
        .iter()
        .find(|o| o.index == output_index)
        .ok_or(VsError::OutputNotFound(output_index))?;
    if out.num_frames <= 1 {
        return Ok(MarkerSearchOutput {
            frame_number: None,
            label: None,
            scanned_frames: 0,
        });
    }

    let step: i64 = if direction < 0 { -1 } else { 1 };
    let limit = max_scan.clamp(1, 2000) as i64;
    let max_idx = (out.num_frames - 1) as i64;
    let is_scene = mode.eq_ignore_ascii_case("scene");
    let mut prev_frame: Option<VsFrameRef> = if is_scene {
        session.get_frame(output_index, start_frame.min(out.num_frames - 1)).ok()
    } else {
        None
    };

    let mut scanned = 0u32;
    for i in 1..=limit {
        let cand = start_frame as i64 + step * i;
        if cand < 0 || cand > max_idx {
            break;
        }
        let n = cand as u32;
        let frame = session.get_frame(output_index, n)?;
        scanned += 1;

        if is_scene {
            let prop_prev = frame.prop_int("_SceneChangePrev");
            if prop_prev == Some(1) {
                return Ok(MarkerSearchOutput {
                    frame_number: Some(n),
                    label: Some("Scene (_SceneChangePrev)".to_string()),
                    scanned_frames: scanned,
                });
            }
            if prop_prev.is_none()
                && let Some(ref pf) = prev_frame
            {
                let (_, mae, _) = compare_plane0_metrics(pf, &frame);
                if mae >= 28.0 {
                    // When stepping backward, if the jump occurs between start_frame and start_frame - 1
                    // then start_frame itself was already the scene start; keep scanning for the previous cut.
                    if step < 0 && n + 1 >= start_frame {
                        prev_frame = Some(frame);
                        continue;
                    }
                    let target = if step < 0 { n + 1 } else { n };
                    return Ok(MarkerSearchOutput {
                        frame_number: Some(target),
                        label: Some(format!("Scene (Δ{mae:.1})")),
                        scanned_frames: scanned,
                    });
                }
            }
            prev_frame = Some(frame);
        } else if let Some(pt) = frame.prop_string("_PictType")
            && pt.eq_ignore_ascii_case("I")
        {
            return Ok(MarkerSearchOutput {
                frame_number: Some(n),
                label: Some("Keyframe (I)".to_string()),
                scanned_frames: scanned,
            });
        }
    }

    Ok(MarkerSearchOutput {
        frame_number: None,
        label: None,
        scanned_frames: scanned,
    })
}

fn sanitize_f64(v: f64) -> f64 {
    if v.is_finite() { v } else { 0.0 }
}
